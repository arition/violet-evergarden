import { callOwnerApi } from '@/lib/ownerApi'
import type { OwnerApiResponse } from '@/lib/ownerApi'
import type { LibraryItemSummary, LibraryPreview } from '@/lib/libraryApi'
import { toLibrarySearchParams } from '@/lib/libraryView'
import type { LibraryFilters } from '@/lib/libraryView'

/** Longest text query `GET /api/search` accepts, in characters. */
export const maxSearchQueryLength = 512

/** Largest query image `POST /api/search/image` accepts: 8 MiB. */
export const maxQueryImageBytes = 8 * 1024 * 1024

/** Image types the reverse image search route decodes. */
export const queryImageTypes = ['image/jpeg', 'image/png', 'image/webp', 'image/gif'] as const

/**
 * One ranked capture from text or image search. `sourcePageId` and `sourcePageUrl` name the
 * webpage an image was captured on; for a webpage hit they point at the page itself.
 */
export interface SearchHit extends LibraryItemSummary {
  sourcePageId: string | null
  sourcePageUrl: string | null
  /** The matched image, or `null` for a text hit without one. */
  preview: LibraryPreview | null
}

/** How an image search hit matched the query image, strongest first. */
export type ImageMatchKind = 'Exact' | 'NearDuplicate' | 'Visual'

/** One capture from "Find Similar" or reverse image search, with its best matching image. */
export interface ImageSearchHit extends SearchHit {
  preview: LibraryPreview
  matchKind: ImageMatchKind
  /** Bits that differ between perceptual hashes, or `null` when either image lacks one. */
  hammingDistance: number | null
  /** Cosine similarity of the visual embeddings, or `null` when either image lacks one. */
  cosineSimilarity: number | null
}

/**
 * Runs a hybrid text search. The route has no tier, media, collection or tag filter, so
 * results always cover the whole library.
 */
export function searchByText(
  query: string,
  signal: AbortSignal,
): Promise<OwnerApiResponse<SearchHit[]>> {
  const params = new URLSearchParams({ q: query })
  return callOwnerApi<SearchHit[]>(`/api/search?${params}`, { signal })
}

/**
 * Sends an image held in memory to reverse image search. The server reads it in memory and does
 * not store it, so nothing is saved to the library.
 */
export function searchByImage(
  image: Blob,
  filters: LibraryFilters,
  signal: AbortSignal,
): Promise<OwnerApiResponse<ImageSearchHit[]>> {
  const params = toImageSearchParams(filters)
  return callOwnerApi<ImageSearchHit[]>(`/api/search/image?${params}`, {
    method: 'POST',
    blob: image,
    signal,
  })
}

/** Finds captures that look like one of an item's images. */
export function findSimilarItems(
  itemId: string,
  assetId: string,
  filters: LibraryFilters,
  signal: AbortSignal,
): Promise<OwnerApiResponse<ImageSearchHit[]>> {
  const params = toImageSearchParams(filters)
  params.set('assetId', assetId)
  return callOwnerApi<ImageSearchHit[]>(
    `/api/items/${encodeURIComponent(itemId)}/similar?${params}`,
    { signal },
  )
}

/** Image search takes the tier and media filters only, not a collection or tag. */
function toImageSearchParams(filters: LibraryFilters): URLSearchParams {
  return toLibrarySearchParams({ ...filters, collectionId: null, tagId: null })
}

/**
 * Checks a pasted, dropped or chosen file against the upload limits before it leaves the
 * browser. Returns a message for the owner, or `null` when the file can be sent. The server
 * still checks the pixel limits.
 */
export function checkQueryImage(file: Blob): string | null {
  if (!(queryImageTypes as readonly string[]).includes(file.type)) {
    return 'Use a JPEG, PNG, WebP or GIF image.'
  }
  if (file.size === 0) {
    return 'This image is empty. Choose another one.'
  }
  if (file.size > maxQueryImageBytes) {
    return 'This image is larger than 8 MB. Use a smaller copy or a screenshot.'
  }
  return null
}
