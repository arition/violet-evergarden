/** Path of the pairing approval screen. */
export const pairingPath = '/pair'

/** The backend issues approval codes as 32 random bytes in unpadded base64url. */
const approvalCodePattern = /^[A-Za-z0-9_-]{43}$/

/** HTML `pattern` attribute equivalent of the approval code format. */
export const approvalCodeInputPattern = '[A-Za-z0-9_\\-]{43}'

/** Result of reading an approval code from a pairing link. */
export type PairingLinkCode =
  | { kind: 'none' }
  | { kind: 'accepted'; code: string }
  | { kind: 'rejected' }

let pendingApprovalCode: string | null = null
let pendingLinkWasRejected = false

/** Checks that a value has the exact approval code shape, with no surrounding text. */
export function isApprovalCode(value: string): boolean {
  return approvalCodePattern.test(value)
}

/**
 * Reads the approval code from a `/pair` link.
 *
 * Extensions should open `/pair#code=...`; browsers never send the fragment to the server.
 * `/pair?code=...` from the published design is still read so older links keep working.
 * A link counts as accepted only when it carries exactly one well-formed code.
 */
export function readPairingLinkCode(search: string, hash: string): PairingLinkCode {
  const fragmentCodes = new URLSearchParams(hash.replace(/^#/, '')).getAll('code')
  const queryCodes = new URLSearchParams(search).getAll('code')
  const codes = [...fragmentCodes, ...queryCodes]
  if (codes.length === 0) {
    return { kind: 'none' }
  }
  const [code] = codes
  return codes.length === 1 && code !== undefined && isApprovalCode(code)
    ? { kind: 'accepted', code }
    : { kind: 'rejected' }
}

/** Reports whether a URL on the pairing path carries any query or fragment that must be scrubbed. */
export function hasPairingLinkParameters(search: string, hash: string): boolean {
  return search.length > 1 || hash.length > 1
}

/**
 * Keeps an approval code from a pairing link in memory until the approval screen shows it.
 * The code survives a detour through sign-in in this tab but not a reload.
 */
export function rememberPairingLinkCode(result: PairingLinkCode) {
  pendingApprovalCode = result.kind === 'accepted' ? result.code : null
  pendingLinkWasRejected = result.kind === 'rejected'
}

/** Keeps a code the owner already entered, for example while they sign in again. */
export function rememberApprovalCode(code: string) {
  pendingApprovalCode = isApprovalCode(code) ? code : null
  pendingLinkWasRejected = false
}

/** Hands the remembered code to the approval screen once and forgets it. */
export function takeRememberedApprovalCode(): { code: string | null; linkWasRejected: boolean } {
  const remembered = { code: pendingApprovalCode, linkWasRejected: pendingLinkWasRejected }
  pendingApprovalCode = null
  pendingLinkWasRejected = false
  return remembered
}

/**
 * Removes a pairing code from the address bar before the app makes any request.
 *
 * Call this before the router starts. It replaces the current history entry with a bare
 * `/pair`, so the code does not stay in history, reach the session check as a referrer, or
 * travel in a sign-in return path.
 */
export function takePairingCodeFromAddressBar(
  location: Pick<Location, 'pathname' | 'search' | 'hash'>,
  history: Pick<History, 'state' | 'replaceState'>,
) {
  if (
    location.pathname.replace(/\/+$/, '') !== pairingPath ||
    !hasPairingLinkParameters(location.search, location.hash)
  ) {
    return
  }
  rememberPairingLinkCode(readPairingLinkCode(location.search, location.hash))
  history.replaceState(history.state, '', pairingPath)
}
