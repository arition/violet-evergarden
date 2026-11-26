import type { LocationQuery, LocationQueryRaw } from 'vue-router'

/** Tier filters, using the names the backend accepts for `tier`. */
export const libraryTiers = ['All', 'Vault', 'Stream', 'Favorites'] as const
export type LibraryTier = (typeof libraryTiers)[number]

/** Media filters, using the names the backend accepts for `media`. */
export const libraryMedia = ['Everything', 'Webpages', 'Images'] as const
export type LibraryMedia = (typeof libraryMedia)[number]

/** How the workspace lays out items: image-first masonry tiles or article cards. */
export const libraryLayouts = ['gallery', 'editorial'] as const
export type LibraryLayout = (typeof libraryLayouts)[number]

/** The part of the view that decides which items the server returns. */
export interface LibraryFilters {
  tier: LibraryTier
  media: LibraryMedia
  /** Shows one collection. Never set together with `tagId`. */
  collectionId: string | null
  /** Shows one tag. Never set together with `collectionId`. */
  tagId: string | null
}

/** Everything the address bar remembers about the workspace view. */
export interface LibraryView extends LibraryFilters {
  layout: LibraryLayout
}

export const defaultLibraryView: LibraryView = {
  tier: 'All',
  media: 'Everything',
  layout: 'gallery',
  collectionId: null,
  tagId: null,
}

/** The address of the last library view shown in this tab. Only filters, never a search. */
let lastLibraryPath = '/'

/** Records the library view the owner is looking at, so other screens can link back to it. */
export function rememberLibraryPath(path: string) {
  lastLibraryPath = path
}

/** The library view to return to from another screen, `/` until one has been shown. */
export function readLibraryReturnPath(): string {
  return lastLibraryPath
}

const uuidPattern = /^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i

/**
 * Reads the workspace view from the route query. Unknown or repeated values fall back to the
 * defaults, and a tag is ignored when a collection is also present.
 */
export function readLibraryView(query: LocationQuery): LibraryView {
  const collectionId = readOne(query.collection, (value) => uuidPattern.test(value))
  return {
    tier: readOne(query.tier, isOneOf(libraryTiers)) ?? defaultLibraryView.tier,
    media: readOne(query.media, isOneOf(libraryMedia)) ?? defaultLibraryView.media,
    layout: readOne(query.layout, isOneOf(libraryLayouts)) ?? defaultLibraryView.layout,
    collectionId: collectionId?.toLowerCase() ?? null,
    tagId:
      collectionId === null
        ? (readOne(query.tag, (value) => uuidPattern.test(value))?.toLowerCase() ?? null)
        : null,
  }
}

/** Writes a view back to a route query, leaving defaults out so plain `/` stays the default. */
export function toLibraryQuery(view: LibraryView): LocationQueryRaw {
  const query: LocationQueryRaw = {}
  if (view.tier !== defaultLibraryView.tier) query.tier = view.tier
  if (view.media !== defaultLibraryView.media) query.media = view.media
  if (view.layout !== defaultLibraryView.layout) query.layout = view.layout
  if (view.collectionId !== null) query.collection = view.collectionId
  else if (view.tagId !== null) query.tag = view.tagId
  return query
}

/** Builds the backend query string for a filter, using the same names as the image search routes. */
export function toLibrarySearchParams(filters: LibraryFilters): URLSearchParams {
  const params = new URLSearchParams({ tier: filters.tier, media: filters.media })
  if (filters.collectionId !== null) params.set('collection', filters.collectionId)
  else if (filters.tagId !== null) params.set('tag', filters.tagId)
  return params
}

/** Returns a single query value that passes `isValid`, or `null` for missing, repeated or invalid values. */
function readOne<T extends string>(
  value: LocationQuery[string] | undefined,
  isValid: (value: string) => value is T,
): T | null
function readOne(
  value: LocationQuery[string] | undefined,
  isValid: (value: string) => boolean,
): string | null
function readOne(value: LocationQuery[string] | undefined, isValid: (value: string) => boolean) {
  return typeof value === 'string' && isValid(value) ? value : null
}

/** Narrows a string to one of a fixed list of names. */
function isOneOf<T extends string>(names: readonly T[]) {
  return (value: string): value is T => (names as readonly string[]).includes(value)
}
