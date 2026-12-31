import { callOwnerApi } from '@/lib/ownerApi'
import type { OwnerApiResponse } from '@/lib/ownerApi'
import type { ItemTagSource, LibraryFacet } from '@/lib/libraryApi'

/** Longest tag or collection name the backend accepts, in characters, after trimming. */
export const maxCurationNameLength = 256

/** Base path of the collection routes. */
const collectionsPath = '/api/library/collections'

/** Base path of one item's curation routes. */
function itemPath(itemId: string) {
  return `/api/library/items/${encodeURIComponent(itemId)}` as const
}

/**
 * Moves a Stream item to Vault, keeping its ID and clearing its expiry. `204` means done, also
 * when the item was already in Vault, and `404` means the item is gone.
 */
export function promoteToVault(itemId: string): Promise<OwnerApiResponse> {
  return callOwnerApi(`${itemPath(itemId)}/promote`, { method: 'PUT' })
}

/** Protects a Stream item from expiry or restores its original expiry date. */
export function setFavorite(itemId: string, isFavorite: boolean): Promise<OwnerApiResponse> {
  return callOwnerApi(`${itemPath(itemId)}/favorite`, { method: 'PUT', json: { isFavorite } })
}

/** Replaces the owner's plain-text notes. A blank value clears them. */
export function setItemNotes(itemId: string, notes: string): Promise<OwnerApiResponse> {
  return callOwnerApi(`${itemPath(itemId)}/notes`, { method: 'PUT', json: { notes } })
}

/** Adds a manual tag. An AI tag with the same name stays separate until it is accepted. */
export function addManualTag(itemId: string, name: string): Promise<OwnerApiResponse> {
  return callOwnerApi(`${itemPath(itemId)}/tags/manual`, { method: 'POST', json: { name } })
}

/** Turns an AI tag into a manual one. */
export function acceptAiTag(itemId: string, tagId: string): Promise<OwnerApiResponse> {
  return callOwnerApi(`${itemPath(itemId)}/tags/ai/${encodeURIComponent(tagId)}/accept`, {
    method: 'PUT',
  })
}

/** Removes only the assignment with this source, leaving the other source's assignment in place. */
export function removeTag(
  itemId: string,
  source: ItemTagSource,
  tagId: string,
): Promise<OwnerApiResponse> {
  return callOwnerApi(`${itemPath(itemId)}/tags/${source}/${encodeURIComponent(tagId)}`, {
    method: 'DELETE',
  })
}

/** Reads the collection picker in 200-row pages. A failed read never replaces the list with a partial result. */
export async function fetchCollections(
  signal?: AbortSignal,
): Promise<OwnerApiResponse<LibraryFacet[]>> {
  const collections = new Map<string, LibraryFacet>()
  const pageSize = 200
  for (let offset = 0; ; offset += pageSize) {
    const response = await callOwnerApi<LibraryFacet[]>(
      offset === 0 ? collectionsPath : `${collectionsPath}?offset=${offset}`,
      { signal },
    )
    if (response.status !== 200 || !Array.isArray(response.body)) return response
    const previousSize = collections.size
    for (const collection of response.body) collections.set(collection.id, collection)
    // Deduplicate overlapping pages and stop if an older server ignores the offset.
    if (response.body.length < pageSize || collections.size === previousSize) {
      return { ...response, body: [...collections.values()] }
    }
  }
}

/** Creates an empty collection. `201` carries the new collection; `400` means the name was rejected. */
export function createCollection(name: string): Promise<OwnerApiResponse<LibraryFacet>> {
  return callOwnerApi<LibraryFacet>(collectionsPath, { method: 'POST', json: { name } })
}

/** Renames a collection. `404` means it was deleted meanwhile. */
export function renameCollection(collectionId: string, name: string): Promise<OwnerApiResponse> {
  return callOwnerApi(`${collectionsPath}/${encodeURIComponent(collectionId)}`, {
    method: 'PUT',
    json: { name },
  })
}

/** Deletes a collection and its memberships. The items stay in the library. */
export function deleteCollection(collectionId: string): Promise<OwnerApiResponse> {
  return callOwnerApi(`${collectionsPath}/${encodeURIComponent(collectionId)}`, {
    method: 'DELETE',
  })
}

/** Collections to add an item to and remove it from. */
export interface ItemCollectionChanges {
  addTo: string[]
  removeFrom: string[]
}

/**
 * Adds an item to some collections and removes it from others in one change. Only memberships
 * change, keeping one item with its existing files. `404` means the item or a collection to add
 * it to is gone, leaving memberships unchanged.
 */
export function changeItemCollections(
  itemId: string,
  changes: ItemCollectionChanges,
): Promise<OwnerApiResponse> {
  return callOwnerApi(`${itemPath(itemId)}/collections`, { method: 'POST', json: changes })
}
