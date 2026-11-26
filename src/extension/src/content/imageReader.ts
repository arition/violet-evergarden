import { imageReadTimeoutMs, maxPassiveImageBytes } from '@/lib/passiveObservation'

/** Bytes of a viewport image and the web address it came from (null for `data:` and `blob:`). */
export interface ImageRead {
  bytes: Uint8Array
  imageUrl: string | null
}

/**
 * Reads the bytes of the image an `<img>` shows, the way the page itself could:
 *
 * - Same-origin images are fetched as the page, with its cookies and referrer, and must not
 *   redirect to another origin (`mode: 'same-origin'`).
 * - Cross-origin images are fetched without credentials in CORS mode, so only servers that
 *   allow other sites to read them succeed. Hotlink-protected CDN images that send no CORS
 *   header are skipped; the extension does not bypass CORS or change the referrer.
 * - `data:` and `blob:` images are read locally.
 *
 * `cache: 'force-cache'` lets the browser answer from the copy it already shows. Anything
 * larger than `maxPassiveImageBytes`, slower than `imageReadTimeoutMs` or not `2xx` gives null.
 */
export async function readImageBytes(
  src: string,
  pageUrl: string,
  signal: AbortSignal,
): Promise<ImageRead | null> {
  let url: URL
  try {
    url = new URL(src, pageUrl)
  } catch {
    return null
  }
  const isLocal = url.protocol === 'data:' || url.protocol === 'blob:'
  if (!isLocal && url.protocol !== 'http:' && url.protocol !== 'https:') {
    return null
  }
  const isSameOrigin = url.origin === new URL(pageUrl).origin
  const init: RequestInit = isLocal
    ? {}
    : isSameOrigin
      ? { mode: 'same-origin', credentials: 'same-origin', cache: 'force-cache' }
      : { mode: 'cors', credentials: 'omit', cache: 'force-cache' }
  try {
    const response = await pageFetch()(url.href, {
      ...init,
      signal: AbortSignal.any([signal, AbortSignal.timeout(imageReadTimeoutMs)]),
    })
    const declaredLength = Number(response.headers.get('Content-Length') ?? '0')
    if (!response.ok || declaredLength > maxPassiveImageBytes) {
      return null
    }
    // A Blob keeps the body in the browser's own storage until its size has been checked.
    const blob = await response.blob()
    if (blob.size === 0 || blob.size > maxPassiveImageBytes) {
      return null
    }
    return { bytes: new Uint8Array(await blob.arrayBuffer()), imageUrl: isLocal ? null : url.href }
  } catch {
    return null
  }
}

/**
 * The page's own `fetch`. Firefox runs a content script's `fetch` with the extension's
 * privileges and exposes the page's as `content.fetch`; Chromium's content script `fetch`
 * already behaves as the page.
 */
function pageFetch(): typeof fetch {
  const content = (globalThis as { content?: { fetch?: typeof fetch } }).content
  return typeof content?.fetch === 'function' ? content.fetch.bind(content) : fetch
}
