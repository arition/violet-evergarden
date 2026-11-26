import { imageReadTimeoutMs, maxPassiveImageBytes } from '@/lib/passiveObservation'

/** Bytes of a viewport image and the web address it came from (null for `data:` and `blob:`). */
export interface ImageRead {
  bytes: Uint8Array
  imageUrl: string | null
}

/** A resource read with the page's own access, kept as a Blob until its size has been checked. */
export interface PageResource {
  blob: Blob
  /** The response's `Content-Type`, lowercased without parameters, or '' when it sent none. */
  contentType: string
  /** The resolved address, or null for `data:` and `blob:` resources. */
  url: string | null
}

/** Limits for one page resource read. */
export interface PageResourceLimits {
  maxBytes: number
  timeoutMs: number
  signal: AbortSignal
}

/**
 * Reads a resource the way the document at `documentUrl` itself could:
 *
 * - Same-origin resources are fetched as the page, with its cookies and referrer, and must not
 *   redirect to another origin (`mode: 'same-origin'`).
 * - Cross-origin resources are fetched without credentials in CORS mode, so only servers that
 *   allow other sites to read them succeed. Hotlink-protected CDNs that send no CORS header
 *   are skipped; the extension does not bypass CORS or change the referrer.
 * - `data:` and `blob:` resources are read locally.
 *
 * `cache: 'force-cache'` lets the browser answer from the copy it already has. Anything larger
 * than `maxBytes`, slower than `timeoutMs` or not `2xx` gives null.
 */
export async function readPageResource(
  src: string,
  documentUrl: string,
  limits: PageResourceLimits,
): Promise<PageResource | null> {
  let url: URL
  try {
    url = new URL(src, documentUrl)
  } catch {
    return null
  }
  const isLocal = url.protocol === 'data:' || url.protocol === 'blob:'
  if (!isLocal && url.protocol !== 'http:' && url.protocol !== 'https:') {
    return null
  }
  const isSameOrigin = url.origin === new URL(documentUrl).origin
  const init: RequestInit = isLocal
    ? {}
    : isSameOrigin
      ? { mode: 'same-origin', credentials: 'same-origin', cache: 'force-cache' }
      : { mode: 'cors', credentials: 'omit', cache: 'force-cache' }
  try {
    const response = await pageFetch()(url.href, {
      ...init,
      signal: AbortSignal.any([limits.signal, AbortSignal.timeout(limits.timeoutMs)]),
    })
    const declaredLength = Number(response.headers.get('Content-Length') ?? '0')
    if (!response.ok || declaredLength > limits.maxBytes) {
      return null
    }
    // A Blob keeps the body in the browser's own storage until its size has been checked.
    const blob = await response.blob()
    if (blob.size === 0 || blob.size > limits.maxBytes) {
      return null
    }
    const contentType = (response.headers.get('Content-Type') ?? blob.type)
      .split(';')[0]!
      .trim()
      .toLowerCase()
    return { blob, contentType, url: isLocal ? null : url.href }
  } catch {
    return null
  }
}

/**
 * Reads the bytes of the image an `<img>` shows, with the page's own access as described in
 * `readPageResource`, up to `maxPassiveImageBytes` and `imageReadTimeoutMs`.
 */
export async function readImageBytes(
  src: string,
  pageUrl: string,
  signal: AbortSignal,
): Promise<ImageRead | null> {
  const resource = await readPageResource(src, pageUrl, {
    maxBytes: maxPassiveImageBytes,
    timeoutMs: imageReadTimeoutMs,
    signal,
  })
  if (resource === null) {
    return null
  }
  try {
    return { bytes: new Uint8Array(await resource.blob.arrayBuffer()), imageUrl: resource.url }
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
