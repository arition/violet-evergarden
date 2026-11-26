/**
 * Returns a captured URL that is safe to put in an `href`: an absolute `http:` or `https:` URL
 * without embedded credentials. Anything else, such as `javascript:` or `data:`, returns `null`
 * so the caller shows plain text instead of a link.
 */
export function toExternalHref(url: string | null): string | null {
  if (url === null) {
    return null
  }
  let parsed: URL
  try {
    parsed = new URL(url)
  } catch {
    return null
  }
  if (parsed.protocol !== 'http:' && parsed.protocol !== 'https:') {
    return null
  }
  if (parsed.username !== '' || parsed.password !== '') {
    return null
  }
  return parsed.href
}
