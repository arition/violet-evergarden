import { callOwnerApi } from '@/lib/ownerApi'
import type { OwnerApiRequest, OwnerApiResponse } from '@/lib/ownerApi'

/** Same-origin owner authentication routes exposed by the backend under `/api/auth`. */
export type AuthApiPath = `/api/auth/${string}`

/** Options for one owner authentication request. */
export type AuthApiRequest = Omit<OwnerApiRequest, 'signal'>

/** Status, parsed JSON body and throttling hint from an owner authentication route. */
export type AuthApiResponse<T = unknown> = OwnerApiResponse<T>

/**
 * Calls an owner authentication route on the page's own origin. The method defaults to `POST`.
 * See `callOwnerApi` for how the request keeps credentials and one-time codes on this origin.
 */
export async function callAuthApi<T = unknown>(
  path: AuthApiPath,
  request: AuthApiRequest = {},
): Promise<AuthApiResponse<T>> {
  const url = new URL(path, window.location.origin)
  if (url.origin !== window.location.origin || !url.pathname.startsWith('/api/auth/')) {
    throw new TypeError('Owner auth requests must stay on this origin.')
  }
  return callOwnerApi<T>(path, { ...request, method: request.method ?? 'POST' })
}

/**
 * Explains the failure statuses every owner auth route shares. Route-specific statuses
 * such as `401` or `409` are handled by the screen that knows what they mean.
 */
export function describeAuthFailure(response: AuthApiResponse): string {
  if (response.status === 429) {
    return response.retryAfterSeconds === null
      ? 'Too many attempts. Wait a moment and try again.'
      : `Too many attempts. Try again in ${response.retryAfterSeconds} seconds.`
  }
  if (response.status === 403) {
    return 'Violet refused this request. Open Violet over HTTPS at its configured address.'
  }
  return 'Violet couldn’t finish this request. Try again shortly.'
}

/** Message shown when the browser cannot reach the API at all. */
export const unreachableMessage = 'Violet can’t be reached. Check your connection and try again.'
