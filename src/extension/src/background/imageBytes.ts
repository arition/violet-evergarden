/**
 * Checks image bytes that came from a page before they are queued. The background computes the
 * SHA-256 itself instead of trusting a hash from the page, and only keeps formats the backend
 * stores: JPEG, PNG, WebP and GIF.
 */

/** An image the background accepted, with its lowercase hex SHA-256. */
export interface InspectedImage {
  sha256: string
  bytes: Uint8Array
}

/** Returns the image with its digest, or null when the bytes are not a supported image format. */
export async function inspectImageBytes(bytes: Uint8Array): Promise<InspectedImage | null> {
  if (!hasSupportedImageSignature(bytes)) {
    return null
  }
  return { sha256: await computeSha256(bytes), bytes }
}

/** Lowercase hex SHA-256 of the bytes, the form the backend's preflight and capture routes use. */
export async function computeSha256(bytes: Uint8Array): Promise<string> {
  const digest = new Uint8Array(await crypto.subtle.digest('SHA-256', bytes as BufferSource))
  return Array.from(digest, (byte) => byte.toString(16).padStart(2, '0')).join('')
}

/** Matches the leading bytes of JPEG, PNG, GIF and WebP files (including minimal headers). */
function hasSupportedImageSignature(bytes: Uint8Array): boolean {
  const startsWith = (signature: readonly number[], offset = 0) =>
    signature.every((byte, index) => bytes[offset + index] === byte)
  const ascii = (text: string) => Array.from(text, (character) => character.charCodeAt(0))
  return (
    startsWith([0xff, 0xd8, 0xff]) ||
    startsWith([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a]) ||
    startsWith(ascii('GIF87a')) ||
    startsWith(ascii('GIF89a')) ||
    (bytes.length >= 16 &&
      startsWith(ascii('RIFF')) &&
      startsWith(ascii('WEBP'), 8) &&
      startsWith(ascii('VP8'), 12) &&
      (bytes[15] === 0x20 || bytes[15] === 0x4c || bytes[15] === 0x58))
  )
}
