import { callOwnerApi } from '@/lib/ownerApi'
import type { OwnerApiResponse } from '@/lib/ownerApi'
import type { ItemTagSource } from '@/lib/libraryApi'

/** Longest tag name the backend accepts, in characters, after trimming. */
export const maxTagNameLength = 256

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
