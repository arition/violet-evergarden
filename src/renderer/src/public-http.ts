import { Resolver } from 'node:dns/promises'
import { request as httpRequest, type IncomingHttpHeaders } from 'node:http'
import { request as httpsRequest } from 'node:https'
import { isIP } from 'node:net'
import { checkServerIdentity, type PeerCertificate } from 'node:tls'
import ipaddr from 'ipaddr.js'

export const maxDocumentBytes = 1024 * 1024
/** Includes the document, subresources and every redirect in a single capture. */
export const maxRequests = 64
const maxAssetBytes = 2 * 1024 * 1024
const maxTotalBytes = 12 * 1024 * 1024
const maxRedirects = 4

/** A top-level navigation blocked by URL or address policy, not a temporary renderer error. */
export class DestinationRejected extends Error {}

/** Checks the URL before resolving any host. The original hostname remains the HTTP and TLS identity. */
export function parsePublicUrl(rawUrl: string): URL {
  const authority = /^(?:https?):\/\/([^/?#]+)/i.exec(rawUrl)?.[1]
  if (
    !authority ||
    /[%@]/.test(authority) ||
    /[\s\\\p{Cc}]/u.test(rawUrl) ||
    rawUrl.length > 4096
  ) {
    throw new DestinationRejected()
  }
  let url: URL
  try {
    url = new URL(rawUrl)
  } catch {
    throw new DestinationRejected()
  }
  const host = extractHostname(url)
  if (
    url.port ||
    (isIP(host)
      ? !isPublicAddress(host)
      : !/^(?:[a-z\d](?:[a-z\d-]{0,61}[a-z\d])?\.)+[a-z\d](?:[a-z\d-]{0,61}[a-z\d])?$/i.test(
          host,
        ) || /\.(?:localhost|local|internal|home\.arpa|onion)$/i.test(host))
  ) {
    throw new DestinationRejected()
  }
  url.hash = ''
  return url
}

/** Normalizes URL brackets and the root DNS label for address classification. */
function extractHostname(url: URL): string {
  return url.hostname.replace(/^\[|\]$|\.$/g, '')
}

/** Allows global unicast only, excluding IANA special-use and IPv6 transition ranges. */
export function isPublicAddress(addressText: string): boolean {
  if (!isIP(addressText) || addressText.includes('%')) return false
  return ipaddr.parse(addressText).range() === 'unicast'
}

/** The wire response from a validated origin, before filtering headers for the browser. */
export type PublicResponse = {
  url: URL
  status: number
  headers: IncomingHttpHeaders
  body: Buffer
}

/** Navigation and subresource transports share limits within one isolated capture. */
export type PublicLoad = (
  url: URL,
  isNavigation: boolean,
  signal: AbortSignal,
) => Promise<PublicResponse>

/** Creates a public-only client with a delivery budget shared by the page and all its dependencies. */
export function createPublicLoad(resolve = resolveHost, dial = requestPinned): PublicLoad {
  let requests = 0
  let remainingBytes = maxTotalBytes
  return async (url, isNavigation, signal) => {
    const deadline = AbortSignal.any([signal, AbortSignal.timeout(4_000)])
    const byteLimit = isNavigation ? maxDocumentBytes : maxAssetBytes
    for (let redirects = 0; ; redirects++) {
      deadline.throwIfAborted()
      if (++requests > maxRequests || remainingBytes <= 0)
        throw new Error('Request budget exhausted')
      url = parsePublicUrl(url.href)
      const host = extractHostname(url)
      const addresses = isIP(host) ? [host] : await resolve(host, deadline)
      if (addresses.some((address) => !isPublicAddress(address))) throw new DestinationRejected()
      if (!addresses.length) throw new Error('No origin addresses')
      let response: PublicResponse | undefined
      for (const address of addresses.slice(0, 8)) {
        try {
          response = await dial(
            url,
            address,
            byteLimit,
            (bytes) => {
              remainingBytes -= bytes
              if (remainingBytes < 0) throw new Error('Response budget exhausted')
            },
            deadline,
          )
          break
        } catch (error) {
          if (
            !['ECONNREFUSED', 'EHOSTUNREACH', 'ENETUNREACH', 'EAFNOSUPPORT'].includes(
              (error as NodeJS.ErrnoException).code ?? '',
            )
          )
            throw error
        }
      }
      if (!response) throw new Error('Origin unreachable')
      if (![301, 302, 303, 307, 308].includes(response.status)) return response
      const location = response.headers.location
      if (!location || redirects >= maxRedirects) throw new Error('Invalid redirect chain')
      if (/[\\\s]/u.test(location) || /^(?:[a-z]+:)?\/\/[^/?#]*[%@]/i.test(location))
        throw new DestinationRejected()
      const nextUrl = parsePublicUrl(new URL(location, url).href)
      // Do not fulfill a response from a different origin under a browser resource's original URL.
      if (!isNavigation && nextUrl.origin !== url.origin)
        throw new Error('Cross-origin resource redirect')
      url = nextUrl
    }
  }
}

/** Queries both address families without resolver search domains and cancels DNS with the request. */
async function resolveHost(host: string, signal: AbortSignal): Promise<string[]> {
  const resolver = new Resolver({ timeout: 1_500, tries: 1 })
  const cancel = () => resolver.cancel()
  signal.throwIfAborted()
  signal.addEventListener('abort', cancel, { once: true })
  try {
    const fqdn = `${host}.`
    const results = await Promise.allSettled([resolver.resolve4(fqdn), resolver.resolve6(fqdn)])
    return results.flatMap((result) => {
      if (result.status === 'fulfilled') return result.value
      if (['ENODATA', 'ENOTFOUND'].includes(result.reason?.code)) return []
      throw result.reason
    })
  } finally {
    signal.removeEventListener('abort', cancel)
  }
}

/** Opens a socket to exactly the approved address with no proxy, cookies, credentials, or automatic redirects. */
async function requestPinned(
  url: URL,
  address: string,
  byteLimit: number,
  chargeBytes: (bytes: number) => void,
  signal: AbortSignal,
): Promise<PublicResponse> {
  const isTls = url.protocol === 'https:'
  const host = extractHostname(url)
  const response = await new Promise<import('node:http').IncomingMessage>((resolve, reject) => {
    const send = isTls ? httpsRequest : httpRequest
    const request = send(
      {
        hostname: address,
        port: isTls ? 443 : 80,
        path: url.pathname + url.search,
        agent: false,
        method: 'GET',
        signal,
        maxHeaderSize: 32 * 1024,
        ...(isTls
          ? {
              rejectUnauthorized: true,
              servername: isIP(host) ? '' : host,
              checkServerIdentity: (_name: string, cert: PeerCertificate) =>
                checkServerIdentity(host, cert),
            }
          : {}),
        headers: {
          host: url.host,
          'accept-encoding': 'identity',
          'user-agent': 'VioletCapture/1.0',
          connection: 'close',
        },
      },
      resolve,
    )
    request.on('error', reject)
    request.end()
  })
  const status = response.statusCode ?? 502
  try {
    if (status < 200 || status >= 300)
      return { url, status, headers: response.headers, body: Buffer.alloc(0) }
    if (
      Number(response.headers['content-length']) > byteLimit ||
      (response.headers['content-encoding'] &&
        response.headers['content-encoding'].toLowerCase() !== 'identity')
    ) {
      throw new Error('Unsupported response size or encoding')
    }
    const chunks: Buffer[] = []
    let size = 0
    for await (const chunk of response as AsyncIterable<Buffer>) {
      chargeBytes(chunk.byteLength)
      size += chunk.byteLength
      if (size > byteLimit) throw new Error('Response too large')
      chunks.push(chunk)
    }
    return { url, status, headers: response.headers, body: Buffer.concat(chunks, size) }
  } finally {
    response.destroy()
  }
}
