/** Same-origin owner authentication routes exposed by the backend under `/api/auth`. */
export type AuthApiPath = `/api/auth/${string}`

/** Options for one owner authentication request. */
export interface AuthApiRequest {
  method?: 'GET' | 'POST'
  /** JSON body. Leave undefined for routes that take no body. */
  json?: unknown
  /** Extra request headers, such as the operator setup token. */
  headers?: Record<string, string>
}

/** Status, parsed JSON body and throttling hint from an owner authentication route. */
export interface AuthApiResponse<T = unknown> {
  status: number
  body: T | null
  /** Seconds from the `Retry-After` header on a throttled response, if the server sent one. */
  retryAfterSeconds: number | null
}

/**
 * Calls an owner authentication route on the page's own origin.
 *
 * The request carries the browser's session cookie but never a referrer, skips the HTTP cache
 * and refuses redirects, so credentials and one-time codes in the body stay on this origin.
 * The browser adds the `Origin` header the backend checks on POST requests.
 */
export async function callAuthApi<T = unknown>(
  path: AuthApiPath,
  request: AuthApiRequest = {},
): Promise<AuthApiResponse<T>> {
  const url = new URL(path, window.location.origin)
  if (url.origin !== window.location.origin || !url.pathname.startsWith('/api/auth/')) {
    throw new TypeError('Owner auth requests must stay on this origin.')
  }
  const headers: Record<string, string> = { Accept: 'application/json', ...request.headers }
  if (request.json !== undefined) {
    headers['Content-Type'] = 'application/json'
  }
  const response = await fetch(url.pathname, {
    method: request.method ?? 'POST',
    headers,
    body: request.json === undefined ? undefined : JSON.stringify(request.json),
    credentials: 'same-origin',
    cache: 'no-store',
    redirect: 'error',
    referrerPolicy: 'no-referrer',
  })
  return {
    status: response.status,
    body: await readJsonBody<T>(response),
    retryAfterSeconds: readRetryAfterSeconds(response.headers.get('Retry-After')),
  }
}

/** Parses a JSON body when the server sent one and ignores empty or non-JSON bodies. */
async function readJsonBody<T>(response: Response): Promise<T | null> {
  if (!response.headers.get('Content-Type')?.includes('json')) {
    return null
  }
  try {
    return (await response.json()) as T
  } catch {
    return null
  }
}

/** Reads a delay in whole seconds. The backend sends seconds, not HTTP dates. */
function readRetryAfterSeconds(value: string | null): number | null {
  if (value === null || !/^\d+$/.test(value.trim())) {
    return null
  }
  return Number(value.trim())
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
