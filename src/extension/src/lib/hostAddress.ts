/**
 * Host comparison for passive capture rules. Every host goes through the WHATWG URL parser
 * first, which lowercases it, turns international names into punycode (`xn--`), decodes
 * percent escapes and rewrites IPv4 shorthand such as `0x7f.1` as `127.0.0.1`. These helpers
 * work on that canonical form and never look anything up over the network.
 */

/**
 * Formats the host of a parsed URL for rule comparison: lowercase ASCII without the trailing
 * dots that make `example.com.` a second spelling of `example.com`. IPv6 keeps its brackets.
 */
export function formatComparableHost(url: URL): string {
  return url.hostname.replace(/\.+$/, '')
}

/** Reads a canonical dotted IPv4 host into its four octets, or null for any other host. */
export function parseIPv4(host: string): number[] | null {
  if (!/^\d{1,3}(?:\.\d{1,3}){3}$/.test(host)) {
    return null
  }
  const octets = host.split('.').map(Number)
  return octets.every((octet) => octet <= 255) ? octets : null
}

/**
 * Reads a bracketed IPv6 host, as the URL parser serializes it, into eight 16-bit groups.
 * The parser always writes hex groups, so an embedded dotted IPv4 tail never reaches here.
 */
export function parseIPv6(host: string): number[] | null {
  if (!host.startsWith('[') || !host.endsWith(']')) {
    return null
  }
  const body = host.slice(1, -1)
  const halves = body.split('::')
  if (halves.length > 2) {
    return null
  }
  const readGroups = (part: string) => (part === '' ? [] : part.split(':'))
  const head = readGroups(halves[0] ?? '')
  const tail = halves.length === 2 ? readGroups(halves[1] ?? '') : []
  const missing = 8 - head.length - tail.length
  if (halves.length === 1 ? missing !== 0 : missing < 1) {
    return null
  }
  const groups = [...head, ...Array<string>(halves.length === 2 ? missing : 0).fill('0'), ...tail]
  if (!groups.every((group) => /^[0-9a-f]{1,4}$/i.test(group))) {
    return null
  }
  return groups.map((group) => Number.parseInt(group, 16))
}

/** True when the host is an IPv4 or IPv6 literal rather than a domain name. */
export function isIpLiteral(host: string): boolean {
  return parseIPv4(host) !== null || parseIPv6(host) !== null
}

/**
 * True when `host` is `domain` or one of its subdomains. The match stops at a label boundary,
 * so `example.com` covers `news.example.com` but not `badexample.com` or
 * `example.com.attacker.test`. IP literals only ever match exactly.
 */
export function isHostWithin(host: string, domain: string): boolean {
  if (host === domain) {
    return true
  }
  return !isIpLiteral(domain) && !isIpLiteral(host) && host.endsWith(`.${domain}`)
}

/**
 * True for an IPv4 address that only makes sense inside a home or office network: "this"
 * network (0/8), loopback (127/8), RFC 1918 ranges (10/8, 172.16/12, 192.168/16), link-local
 * (169.254/16) and carrier-grade NAT (100.64/10, which Tailscale also uses).
 */
export function isLocalIPv4(octets: readonly number[]): boolean {
  const [a = -1, b = -1] = octets
  return (
    a === 0 ||
    a === 10 ||
    a === 127 ||
    (a === 100 && b >= 64 && b <= 127) ||
    (a === 169 && b === 254) ||
    (a === 172 && b >= 16 && b <= 31) ||
    (a === 192 && b === 168)
  )
}

/**
 * True for an IPv6 address that stays on the local network: unspecified (`::`), loopback
 * (`::1`), unique local (fc00::/7), link-local (fe80::/10) and the retired site-local range
 * (fec0::/10). Addresses that carry an IPv4 address in their last 32 bits (IPv4-mapped,
 * IPv4-compatible, IPv4-translated and the NAT64 prefix 64:ff9b::/96) are judged by that
 * IPv4 address, so `[::ffff:127.0.0.1]` counts as loopback.
 */
export function isLocalIPv6(groups: readonly number[]): boolean {
  const [g0 = 0, g1 = 0, g2 = 0, g3 = 0, g4 = 0, g5 = 0, g6 = 0, g7 = 0] = groups
  const hasZeroPrefix = g0 === 0 && g1 === 0 && g2 === 0 && g3 === 0
  if (hasZeroPrefix && g4 === 0 && g5 === 0 && g6 === 0 && (g7 === 0 || g7 === 1)) {
    return true
  }
  if ((g0 & 0xfe00) === 0xfc00 || (g0 & 0xffc0) === 0xfe80 || (g0 & 0xffc0) === 0xfec0) {
    return true
  }
  const hasEmbeddedIPv4 =
    // IPv4-compatible `::a.b.c.d` and IPv4-mapped `::ffff:a.b.c.d`.
    (hasZeroPrefix && g4 === 0 && (g5 === 0 || g5 === 0xffff)) ||
    // IPv4-translated `::ffff:0:a.b.c.d`.
    (hasZeroPrefix && g4 === 0xffff && g5 === 0) ||
    // NAT64 `64:ff9b::a.b.c.d`.
    (g0 === 0x64 && g1 === 0xff9b && g2 === 0 && g3 === 0 && g4 === 0 && g5 === 0)
  return hasEmbeddedIPv4 && isLocalIPv4([g6 >> 8, g6 & 0xff, g7 >> 8, g7 & 0xff])
}
