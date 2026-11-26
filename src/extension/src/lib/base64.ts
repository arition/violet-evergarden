/**
 * Standard Base64 for image bytes. Chromium passes runtime messages as JSON, so bytes cross
 * from a content script to the background as Base64 text, which is also the form the capture
 * routes take.
 */

/** Bytes encoded per `String.fromCharCode` call, small enough to stay under argument limits. */
const chunkSize = 0x8000

/** Encodes bytes as standard Base64 with padding. */
export function encodeBase64(bytes: Uint8Array): string {
  let binary = ''
  for (let start = 0; start < bytes.length; start += chunkSize) {
    binary += String.fromCharCode(...bytes.subarray(start, start + chunkSize))
  }
  return btoa(binary)
}

/** Decodes standard Base64 with padding, or returns null when the text is not valid Base64. */
export function decodeBase64(text: string): Uint8Array | null {
  if (text.length % 4 !== 0 || !/^[A-Za-z0-9+/]*={0,2}$/.test(text)) {
    return null
  }
  let binary: string
  try {
    binary = atob(text)
  } catch {
    return null
  }
  const bytes = new Uint8Array(binary.length)
  for (let index = 0; index < binary.length; index += 1) {
    bytes[index] = binary.charCodeAt(index)
  }
  return bytes
}
