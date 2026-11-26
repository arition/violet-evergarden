import {
  formatComparableHost,
  isHostWithin,
  isLocalIPv4,
  isLocalIPv6,
  parseIPv4,
  parseIPv6,
} from './hostAddress'

/**
 * Built-in kinds of page that passive capture always skips, whatever the owner's domain rules
 * say. `local-network` covers addresses only reachable at home or work, and `violet-server` is
 * the paired Violet server itself, so the extension never captures the vault into the vault.
 *
 * The sign-in, webmail and banking checks are heuristics over host names and URL paths that
 * catch common patterns; the global pause and `Block Domain` rules cover other sites.
 */
export type SensitiveSiteCategory =
  | 'local-network'
  | 'violet-server'
  | 'sign-in'
  | 'webmail'
  | 'banking'

/** Names that resolve only on a local network or on this machine, matched with subdomains. */
const localNetworkDomains = ['localhost', 'local', 'lan', 'home.arpa', 'internal', 'localdomain']

/** First host labels used for sign-in services, such as `accounts.google.com`. */
const signInHostLabels = new Set([
  'login',
  'logon',
  'signin',
  'auth',
  'sso',
  'accounts',
  'account',
  'id',
  'idp',
  'oauth',
  'identity',
  'appleid',
  'secure',
])

/** Identity providers whose every page belongs to a sign-in flow. */
const signInDomains = [
  'okta.com',
  'auth0.com',
  'onelogin.com',
  'duosecurity.com',
  'microsoftonline.com',
]

/** Path segments of sign-in, sign-up and password pages, compared after normalizing. */
const signInPathSegments = new Set([
  'login',
  'logon',
  'signin',
  'sign-in',
  'signup',
  'sign-up',
  'register',
  'auth',
  'oauth',
  'oauth2',
  'authorize',
  'sso',
  'saml',
  '2fa',
  'mfa',
  'otp',
  'password',
  'reset-password',
  'forgot-password',
  'logout',
  'signout',
  'wp-login',
  'wp-admin',
])

/** First host labels used for webmail, such as `mail.yahoo.com` or `outlook.office.com`. */
const webmailHostLabels = new Set(['mail', 'webmail', 'email', 'outlook', 'owa'])

/** Mail providers whose apps live on hosts without a mail label. */
const webmailDomains = [
  'fastmail.com',
  'proton.me',
  'protonmail.com',
  'tuta.com',
  'tutanota.com',
  'hey.com',
  'icloud.com',
]

/** Path segments of self-hosted webmail, such as Outlook Web Access at `/owa`. */
const webmailPathSegments = new Set(['mail', 'webmail', 'owa', 'roundcube'])

/** Banks and payment services whose host names do not contain "bank". */
const bankingDomains = [
  'chase.com',
  'wellsfargo.com',
  'citi.com',
  'capitalone.com',
  'schwab.com',
  'fidelity.com',
  'vanguard.com',
  'americanexpress.com',
  'discover.com',
  'paypal.com',
  'venmo.com',
  'hsbc.com',
  'barclays.co.uk',
  'santander.com',
  'revolut.com',
  'wise.com',
  'monzo.com',
  'ally.com',
  'robinhood.com',
  'coinbase.com',
  'dashboard.stripe.com',
]

/**
 * Finds the built-in category a page URL falls under, or null when none applies.
 * `violetServerHost` is the paired server's host name, without a port.
 */
export function findSensitiveCategory(
  url: URL,
  violetServerHost: string | null,
): SensitiveSiteCategory | null {
  const host = formatComparableHost(url)
  if (isLocalNetworkHost(host)) {
    return 'local-network'
  }
  if (violetServerHost !== null && host === violetServerHost) {
    return 'violet-server'
  }
  const hostLabels = host.split('.')
  const firstLabel = hostLabels[0] ?? ''
  const segments = extractPathSegments(url)
  // Credentials in the URL indicate an authenticated address even on an ordinary page.
  if (
    url.username !== '' ||
    url.password !== '' ||
    signInHostLabels.has(firstLabel) ||
    signInDomains.some((domain) => isHostWithin(host, domain)) ||
    segments.some((segment) => signInPathSegments.has(segment))
  ) {
    return 'sign-in'
  }
  if (
    webmailHostLabels.has(firstLabel) ||
    webmailDomains.some((domain) => isHostWithin(host, domain)) ||
    segments.some((segment) => webmailPathSegments.has(segment))
  ) {
    return 'webmail'
  }
  if (
    hostLabels.some((label) => label.includes('bank')) ||
    bankingDomains.some((domain) => isHostWithin(host, domain)) ||
    segments.some((segment) => segment.includes('banking'))
  ) {
    return 'banking'
  }
  return null
}

/**
 * True for hosts that only exist on a local network: loopback and private IP addresses,
 * single-label names such as `nas`, and names under `localhost`, `local`, `lan`, `home.arpa`,
 * `internal` or `localdomain`.
 */
function isLocalNetworkHost(host: string): boolean {
  const ipv4 = parseIPv4(host)
  if (ipv4 !== null) {
    return isLocalIPv4(ipv4)
  }
  const ipv6 = parseIPv6(host)
  if (ipv6 !== null) {
    return isLocalIPv6(ipv6)
  }
  return !host.includes('.') || localNetworkDomains.some((domain) => isHostWithin(host, domain))
}

/** How many rounds of percent-decoding to undo, so `%256Cogin` is still read as `login`. */
const maxDecodeRounds = 3

/**
 * Extracts normalized segments from the pathname and any hash route such as `#/login`: percent
 * escapes decoded, lowercase, `;` parameters and file extensions dropped, and `_` read as `-`
 * so `users/sign_in` and `login.php` match the lists above.
 */
function extractPathSegments(url: URL): string[] {
  const hashRoute = /^#!?\//.test(url.hash) ? url.hash.replace(/^#!?/, '') : ''
  return [url.pathname, hashRoute]
    .flatMap((path) => decodePercentRepeatedly(path).split(/[/\\]/))
    .map((segment) => {
      const withoutParameters = segment.toLowerCase().split(';')[0] ?? ''
      const withoutExtension = withoutParameters.split('.')[0] ?? ''
      return withoutExtension.replaceAll('_', '-').trim()
    })
    .filter((segment) => segment !== '')
}

/** Undoes percent-encoding up to `maxDecodeRounds` times, keeping the last valid string. */
function decodePercentRepeatedly(text: string): string {
  let decoded = text
  for (let round = 0; round < maxDecodeRounds; round += 1) {
    let next: string
    try {
      next = decodeURIComponent(decoded)
    } catch {
      return decoded
    }
    if (next === decoded) {
      return decoded
    }
    decoded = next
  }
  return decoded
}
