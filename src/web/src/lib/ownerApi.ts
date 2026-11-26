/** Same-origin backend routes under `/api`, optionally with a query string. */
export type OwnerApiPath = `/api/${string}`

/** Options for one request to the owner's backend. */
export interface OwnerApiRequest {
  /** Defaults to `GET`. */
  method?: 'GET' | 'POST' | 'PUT' | 'DELETE'
  /** JSON body. Leave undefined for routes that take no body. */
  json?: unknown
  /**
   * Raw body sent as-is with its own type as `Content-Type`, such as an image for reverse
   * image search. Do not combine it with `json`.
   */
  blob?: Blob
  /** Extra request headers, such as the operator setup token. */
  headers?: Record<string, string>
  /** Cancels the request, for example when a newer request replaces it. */
  signal?: AbortSignal
}

/** Status, parsed JSON body and throttling hint from a backend route. */
export interface OwnerApiResponse<T = unknown> {
  status: number
  body: T | null
  /** Seconds from the `Retry-After` header on a throttled response, if the server sent one. */
  retryAfterSeconds: number | null
}

/**
 * Calls a backend route on the page's own origin.
 *
 * The request carries the browser's session cookie but never a referrer, skips the HTTP cache
 * and refuses redirects, so credentials in the body and the session stay on this origin. The
 * browser adds the `Origin` header the backend checks.
 */
export async function callOwnerApi<T = unknown>(
  path: OwnerApiPath,
  request: OwnerApiRequest = {},
): Promise<OwnerApiResponse<T>> {
  const url = new URL(path, window.location.origin)
  if (url.origin !== window.location.origin || !url.pathname.startsWith('/api/')) {
    throw new TypeError('Owner API requests must stay on this origin.')
  }
  const headers: Record<string, string> = { Accept: 'application/json', ...request.headers }
  let body: BodyInit | undefined
  if (request.json !== undefined) {
    headers['Content-Type'] = 'application/json'
    body = JSON.stringify(request.json)
  } else if (request.blob !== undefined) {
    headers['Content-Type'] = request.blob.type
    body = request.blob
  }
  const response = await fetch(url.pathname + url.search, {
    method: request.method ?? 'GET',
    headers,
    body,
    credentials: 'same-origin',
    cache: 'no-store',
    redirect: 'error',
    referrerPolicy: 'no-referrer',
    signal: request.signal,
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

/** Tells an aborted request apart from a network failure. */
export function isAbortError(error: unknown): boolean {
  return (
    typeof error === 'object' && error !== null && 'name' in error && error.name === 'AbortError'
  )
}

/**
 * Reads the `detail` of a problem response. The backend writes these itself and never repeats
 * submitted values in them, so screens can show one when it explains a refusal better than a
 * generic message. Returns `null` when there is none.
 */
export function readProblemDetail(response: OwnerApiResponse): string | null {
  const body = response.body
  if (typeof body !== 'object' || body === null || !('detail' in body)) {
    return null
  }
  const detail = body.detail
  return typeof detail === 'string' && detail.trim() !== '' && detail.length <= 400 ? detail : null
}
