/**
 * URL clean-up for passive captures. Every page and image address goes through
 * `sanitizeCaptureUrl` before it is queued, so sign-in details, one-time codes and signed
 * download parameters never reach the outbox or the server.
 */

/** The longest URL the backend accepts (`MaxUrlChars` in `CaptureInput.cs`). */
export const maxCaptureUrlLength = 4096

/** Query parameter names dropped whole, compared lowercased with `-` read as `_`. */
const secretParameterNames = new Set([
  'code',
  'state',
  'key',
  'sig',
  'sid',
  'otp',
  'nonce',
  'ticket',
  'hmac',
  'jwt',
  'expires',
  'policy',
  'key_pair_id',
  'phpsessid',
  'jsessionid',
  'aspsessionid',
  'cfid',
  'cftoken',
])

/**
 * Parts of query parameter names that mark a secret, such as `access_token`, `api_key`,
 * `X-Amz-Signature`, `session_id` or `auth_code`. Matched against the lowercased name with `-`
 * read as `_`; `auth` counts only as a whole word, so `author` stays.
 */
const secretParameterPattern =
  /token|secret|passw|pwd|session|(?:^|_)auth(?:$|_|key|code|orization)|signature|api_?key|credential|^x_amz_|^x_goog_/

/**
 * Returns the address as it may be stored with a capture, or null when it is not an `http:` or
 * `https:` URL the backend accepts. The user name, password and fragment are dropped, and so
 * are query parameters and `;jsessionid=` style path parameters that look like secrets.
 * `base` resolves a relative address, such as an image `src`.
 */
export function sanitizeCaptureUrl(value: string, base?: string): string | null {
  let url: URL
  try {
    url = new URL(value, base)
  } catch {
    return null
  }
  if (url.protocol !== 'http:' && url.protocol !== 'https:') {
    return null
  }
  url.username = ''
  url.password = ''
  url.hash = ''
  url.pathname = url.pathname.replace(/;[^/]*(?:session|sid)[^/]*/gi, '')
  for (const name of new Set(url.searchParams.keys())) {
    if (isSecretParameter(name)) {
      url.searchParams.delete(name)
    }
  }
  const href = url.href
  return href.length > maxCaptureUrlLength ? null : href
}

/**
 * Picks the canonical address for a page: the page's `<link rel="canonical">` when it points to
 * the same origin, otherwise the page itself. A page can name any address there, so a
 * cross-origin canonical link is ignored rather than trusted.
 */
export function selectCanonicalPageUrl(
  pageUrl: string,
  canonicalHref: string | null,
): string | null {
  const page = sanitizeCaptureUrl(pageUrl)
  if (page === null || canonicalHref === null) {
    return page
  }
  const canonical = sanitizeCaptureUrl(canonicalHref, pageUrl)
  return canonical !== null && new URL(canonical).origin === new URL(page).origin ? canonical : page
}

/** Whether a query parameter name looks like it carries a credential or a signature. */
function isSecretParameter(name: string): boolean {
  const normalized = name.toLowerCase().replaceAll('-', '_')
  return secretParameterNames.has(normalized) || secretParameterPattern.test(normalized)
}
