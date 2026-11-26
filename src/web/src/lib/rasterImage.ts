/** Image types the backend decodes for image search and direct saves. */
export const rasterImageTypes = ['image/jpeg', 'image/png', 'image/webp', 'image/gif'] as const

/**
 * Checks an image's type and size before it leaves the browser. Returns a message for the
 * owner, or `null` when the file can be sent. The server checks the bytes again.
 */
export function checkRasterImage(file: Blob, maxBytes: number): string | null {
  if (!(rasterImageTypes as readonly string[]).includes(file.type)) {
    return 'Use a JPEG, PNG, WebP or GIF image.'
  }
  if (file.size === 0) {
    return 'This image is empty. Choose another one.'
  }
  if (file.size > maxBytes) {
    return `This image is larger than ${Math.round(maxBytes / (1024 * 1024))} MB. Use a smaller copy or a screenshot.`
  }
  return null
}
