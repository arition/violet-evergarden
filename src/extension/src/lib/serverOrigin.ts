/** The Violet server the extension talks to, checked and reduced to its HTTPS origin. */
export interface ServerOrigin {
  /** Serialized origin such as `https://violet.example.net` or `https://nas.example:8443`. */
  origin: string
  /**
   * Host permission requested for this server. Chromium match patterns can carry the port.
   * Firefox ignores ports in match patterns, so its pattern covers every port on the host,
   * and the background code enforces the exact origin on every request instead.
   */
  permissionPattern: string
}

/** Result of reading a server address the owner typed. */
export type ServerOriginResult = { ok: true; server: ServerOrigin } | { ok: false; message: string }

/**
 * Reads a server address typed by the owner.
 *
 * A bare host such as `violet.example.net` is treated as HTTPS. Plain HTTP, credentials, paths
 * other than `/`, queries and fragments are refused because the backend only accepts device
 * requests over HTTPS at its configured origin.
 */
export function parseServerOrigin(
  input: string,
  isFirefox = import.meta.env.FIREFOX,
): ServerOriginResult {
  const trimmed = input.trim()
  if (trimmed === '') {
    return { ok: false, message: 'Enter the address of your Violet server.' }
  }
  // `violet.example.net:8443` has no scheme even though it contains a colon.
  const withScheme = /^[a-z][a-z0-9+.-]*:\/\//i.test(trimmed) ? trimmed : `https://${trimmed}`
  let url: URL
  try {
    url = new URL(withScheme)
  } catch {
    return { ok: false, message: 'Enter a server address such as https://violet.example.net.' }
  }
  if (url.protocol !== 'https:') {
    return { ok: false, message: 'Violet only pairs over HTTPS. Use an https:// address.' }
  }
  if (url.username !== '' || url.password !== '') {
    return { ok: false, message: 'Remove the user name or password from the address.' }
  }
  if (url.pathname !== '/' || url.search !== '' || url.hash !== '') {
    return {
      ok: false,
      message: 'Enter only the server origin, without a path, query or fragment.',
    }
  }
  const host = isFirefox ? url.hostname : url.host
  return { ok: true, server: { origin: url.origin, permissionPattern: `https://${host}/*` } }
}

/**
 * Builds a URL for an API route and checks that it stays on the configured origin, so a
 * crafted path can never send the device token to another host.
 */
export function serverUrl(origin: string, path: `/api/${string}`): URL {
  const url = new URL(path, origin)
  if (url.origin !== origin) {
    throw new TypeError('Server requests must stay on the configured origin.')
  }
  return url
}
