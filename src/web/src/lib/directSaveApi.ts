import { describeAuthFailure } from '@/lib/authApi'
import { callOwnerApi, readProblemDetail } from '@/lib/ownerApi'
import type { OwnerApiResponse } from '@/lib/ownerApi'
import { checkRasterImage } from '@/lib/rasterImage'

/** Largest image `POST /api/library/save/image` accepts: 16 MiB. */
export const maxSavedImageBytes = 16 * 1024 * 1024

/** The saved item from a direct save. Direct saves always land in Vault without expiry. */
export interface DirectSaveResult {
  id: string
  tier: 'Vault'
  expiresAt: null
}

/**
 * Asks the server to fetch and archive a public `http(s)` page in Vault. The browser never
 * requests the page itself. `400` means the server refused the address before fetching it.
 */
export function saveUrlToVault(url: string): Promise<OwnerApiResponse<DirectSaveResult>> {
  return callOwnerApi<DirectSaveResult>('/api/library/save/url', {
    method: 'POST',
    json: { url },
  })
}

/** Uploads one image's raw bytes to Vault, with its own type as `Content-Type`. */
export function saveImageToVault(image: Blob): Promise<OwnerApiResponse<DirectSaveResult>> {
  return callOwnerApi<DirectSaveResult>('/api/library/save/image', { method: 'POST', blob: image })
}

/** Checks an image against the save limits; returns a message, or `null` when it can be sent. */
export function checkSavedImage(image: Blob): string | null {
  return checkRasterImage(image, maxSavedImageBytes)
}

/**
 * Checks that an address can be sent for a server-side save: an absolute `http` or `https` URL
 * without credentials. Returns a message, or `null`. The server applies its own stricter
 * destination policy.
 */
export function checkSaveUrl(value: string): string | null {
  const trimmed = value.trim()
  if (trimmed === '') {
    return 'Enter the address of the page to save.'
  }
  let url: URL
  try {
    url = new URL(trimmed)
  } catch {
    return 'Enter a full address that starts with https:// or http://.'
  }
  if (url.protocol !== 'https:' && url.protocol !== 'http:') {
    return 'Violet can save only http and https pages.'
  }
  if (url.username !== '' || url.password !== '') {
    return 'Remove the user name or password from the address.'
  }
  return null
}

/**
 * Explains a refused direct save. Handles every status except `401`, which the screen checks
 * against the session first.
 */
export function describeSaveFailure(response: OwnerApiResponse, kind: 'url' | 'image'): string {
  const detail = readProblemDetail(response)
  switch (response.status) {
    case 400:
      return kind === 'url'
        ? 'Violet can’t save this address. Use a public http or https page on the standard port.'
        : 'This file isn’t a JPEG, PNG, WebP or GIF image Violet can read.'
    case 409:
      return detail ?? 'Violet couldn’t save this with the current settings. Try again.'
    case 413:
      return 'This image is larger than 16 MB. Use a smaller copy or a screenshot.'
    case 415:
      return 'Use a JPEG, PNG, WebP or GIF image.'
    case 502:
      return 'The site didn’t return a page Violet could save. Check the address or try again later.'
    case 503:
      return kind === 'url'
        ? (detail ?? 'Saving pages is busy or took too long. Try again shortly.')
        : 'Violet is busy right now. Try again shortly.'
    default:
      return describeAuthFailure(response)
  }
}
