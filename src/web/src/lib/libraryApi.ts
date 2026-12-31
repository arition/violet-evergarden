import { callOwnerApi } from '@/lib/ownerApi'
import type { OwnerApiResponse } from '@/lib/ownerApi'
import { toLibrarySearchParams } from '@/lib/libraryView'
import type { LibraryFilters } from '@/lib/libraryView'

/** Items per page. The backend accepts up to 60. */
export const libraryPageSize = 40

/** The primary image of an item, in original pixels. */
export interface LibraryPreview {
  assetId: string
  width: number
  height: number
  /** Whether `GET /api/media/{assetId}/thumbnail` can serve a WebP preview. */
  hasThumbnail: boolean
}

/** The fields every capture carries, whether it was listed, read alone or found by search. */
export interface LibraryItemSummary {
  id: string
  kind: 'Webpage' | 'Image'
  tier: 'Stream' | 'Vault'
  title: string | null
  canonicalUrl: string | null
  domain: string | null
}

/** One capture as `GET /api/library/items` lists it and `GET /api/library/items/{id}` reads it. */
export interface LibraryItem extends LibraryItemSummary {
  /** ISO 8601 timestamp with up to seven fractional digits. */
  capturedAt: string
  /** When a Stream item will be removed, or `null` for Vault items. */
  expiresAt: string | null
  isFavorite: boolean
  /** Plain text from the start of the page. Render it as text, never as HTML. */
  excerpt: string | null
  preview: LibraryPreview | null
}

/** Who put a tag on an item: the owner, or AI enrichment awaiting the owner's review. */
export type ItemTagSource = 'manual' | 'ai'

/** One tag assignment. A tag both the owner and AI assigned appears twice, once per source. */
export interface ItemTag {
  id: string
  name: string
  source: ItemTagSource
}

/** A collection an item belongs to. */
export interface ItemCollection {
  id: string
  name: string
}

/** One capture as `GET /api/library/items/{id}` reads it for the item view. */
export interface LibraryItemDetail extends LibraryItem {
  /** The owner's plain-text notes, if any. */
  notes?: string | null
  /** The full extracted Markdown. It comes from a captured page, so treat it as untrusted. */
  readableMarkdown: string | null
  /** Whether a single-file HTML snapshot is stored. Only Vault webpages have one. */
  hasHtmlSnapshot: boolean
  /** Whether a full-page screenshot is stored. Only Vault webpages have one. */
  hasVisualSnapshot: boolean
  /** Sorted by name, then source. */
  tags: ItemTag[]
  /** The collections the item belongs to, sorted by name. */
  collections: ItemCollection[]
}

/** One page of items, newest first, and the opaque cursor for the next one. */
export interface LibraryPage {
  items: LibraryItem[]
  nextCursor: string | null
}

/** A collection or tag and how many items it holds. */
export interface LibraryFacet {
  id: string
  name: string
  itemCount: number
}

/** Up to 200 collections by name and the most used tags. */
export interface LibraryFacets {
  collections: LibraryFacet[]
  tags: LibraryFacet[]
}

/** Requests one page of items for a filter, starting after `cursor` when given. */
export function fetchLibraryPage(
  filters: LibraryFilters,
  cursor: string | null,
  signal?: AbortSignal,
): Promise<OwnerApiResponse<LibraryPage>> {
  const params = toLibrarySearchParams(filters)
  params.set('limit', String(libraryPageSize))
  if (cursor !== null) params.set('cursor', cursor)
  return callOwnerApi<LibraryPage>(`/api/library/items?${params}`, { signal })
}

/** Requests one capture. A `404` means it does not exist, for example after Stream retention removed it. */
export function fetchLibraryItem(
  id: string,
  signal?: AbortSignal,
): Promise<OwnerApiResponse<LibraryItemDetail>> {
  return callOwnerApi<LibraryItemDetail>(`/api/library/items/${encodeURIComponent(id)}`, { signal })
}

/** Requests the collections and tags shown in the sidebar. */
export function fetchLibraryFacets(signal?: AbortSignal): Promise<OwnerApiResponse<LibraryFacets>> {
  return callOwnerApi<LibraryFacets>('/api/library/facets', { signal })
}

/** Same-origin URL of an asset's WebP preview. The session cookie authorizes it. */
export function thumbnailUrl(assetId: string): string {
  return `/api/media/${encodeURIComponent(assetId)}/thumbnail`
}

/** Same-origin URL of a Vault webpage's full-page screenshot. The session cookie authorizes it. */
export function screenshotUrl(itemId: string): string {
  return `/api/library/items/${encodeURIComponent(itemId)}/screenshot`
}

/**
 * Orders items the way the backend pages them: newest capture first, then descending ID.
 * Fractional seconds are compared as text so the server's microsecond precision is kept.
 */
export function compareLibraryOrder(a: LibraryItem, b: LibraryItem): number {
  const [aMilliseconds, aFraction] = splitTimestamp(a.capturedAt)
  const [bMilliseconds, bFraction] = splitTimestamp(b.capturedAt)
  if (aMilliseconds !== bMilliseconds) return bMilliseconds - aMilliseconds
  if (aFraction !== bFraction) return aFraction < bFraction ? 1 : -1
  if (a.id === b.id) return 0
  return a.id < b.id ? 1 : -1
}

/** Splits an ISO timestamp into whole-second epoch milliseconds and seven fractional digits. */
function splitTimestamp(value: string): [number, string] {
  const match = /^(.+T\d{2}:\d{2}:\d{2})(?:\.(\d+))?(Z|[+-]\d{2}:\d{2})$/.exec(value)
  if (match === null) {
    return [Date.parse(value) || 0, '0000000']
  }
  return [Date.parse(`${match[1]}${match[3]}`), (match[2] ?? '').padEnd(7, '0').slice(0, 7)]
}

/**
 * Reads a contiguous range through the oldest item on screen. A burst can fill several new
 * pages, and promotions can change which items match anywhere in the loaded range. Keep the
 * previous view intact if any request fails.
 */
export async function refreshLibraryPages(
  current: LibraryPage,
  readPage: (cursor: string | null) => Promise<LibraryPage | null>,
): Promise<LibraryPage | null> {
  const oldest = current.items.at(-1)
  const items: LibraryItem[] = []
  let cursor: string | null = null
  do {
    const page = await readPage(cursor)
    if (page === null || oldest === undefined) return page
    const last = page.items.at(-1)
    if (last === undefined) return { items, nextCursor: null }
    const order = compareLibraryOrder(last, oldest)
    if (order > 0 && current.nextCursor !== null) {
      // Leave older items for Load More. If the old boundary itself left the filter, use
      // the full fresh page and its cursor so the cursor always follows the last item shown.
      const boundary = page.items.findIndex((item) => item.id === oldest.id)
      if (boundary !== -1) {
        items.push(...page.items.slice(0, boundary + 1))
        return { items, nextCursor: current.nextCursor }
      }
    }
    items.push(...page.items)
    cursor = page.nextCursor
    if (order >= 0) break
  } while (cursor !== null)
  return { items, nextCursor: cursor }
}
