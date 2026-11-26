import { callAuthApi } from '@/lib/authApi'

/** What this tab knows about the owner's browser session. */
type OwnerSessionState = 'unknown' | 'active' | 'signed-out'

let sessionState: OwnerSessionState = 'unknown'

/**
 * Reports whether the owner's `HttpOnly` session cookie is still accepted.
 *
 * Page scripts cannot read the cookie, so the first check asks the server and later checks
 * reuse the answer until a screen marks the session as changed.
 */
export async function hasOwnerSession(): Promise<boolean> {
  if (sessionState === 'unknown') {
    return (await askServerForOwnerSession()) === 'active'
  }
  return sessionState === 'active'
}

/**
 * Asks the server whether the session cookie is still accepted, without reusing an earlier
 * answer. Returns `unreachable`, and forgets the earlier answer, when the request fails, so a
 * network outage is not mistaken for a sign-out.
 */
export async function askServerForOwnerSession(): Promise<'active' | 'signed-out' | 'unreachable'> {
  sessionState = 'unknown'
  try {
    const response = await callAuthApi('/api/auth/session', { method: 'GET' })
    sessionState = response.status === 204 ? 'active' : 'signed-out'
    return sessionState
  } catch {
    return 'unreachable'
  }
}

/** Records that setup, password, TOTP, or passkey sign-in just issued a session cookie. */
export function markOwnerSignedIn() {
  sessionState = 'active'
}

/**
 * Asks the server again after a `401`, which some routes return both for a wrong password
 * and for an expired session.
 */
export async function recheckOwnerSession(): Promise<boolean> {
  sessionState = 'unknown'
  return hasOwnerSession()
}

/**
 * Checks whether the browser session is still active after a `401`, calling `onSessionEnded`
 * when it has expired.
 */
export async function confirmOwnerSessionOrEnd(onSessionEnded: () => void): Promise<boolean> {
  if (await recheckOwnerSession()) {
    return true
  }
  onSessionEnded()
  return false
}

/**
 * Revokes the current browser session and returns whether it has ended. A `401` means the
 * server had already ended it. Any other outcome leaves the session in place.
 */
export async function signOutOwner(): Promise<boolean> {
  try {
    const response = await callAuthApi('/api/auth/logout')
    if (response.status === 204 || response.status === 401) {
      sessionState = 'signed-out'
      return true
    }
  } catch {
    // The session may still be live, so keep the current state.
  }
  return false
}
