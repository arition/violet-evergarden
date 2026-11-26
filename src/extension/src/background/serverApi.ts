import { serverUrl } from '@/lib/serverOrigin'

/** Status, optional JSON body and throttling hint from a server route. */
export interface ServerResponse<T> {
  kind: 'response'
  status: number
  body: T | null
  /** Seconds from a numeric `Retry-After` header, if the server sent one. */
  retryAfterSeconds: number | null
}

/**
 * Outcome of a request to the Violet server. `unreachable` covers offline, DNS, TLS and
 * timeout failures. `redirected` means the server answered with a redirect, which the
 * extension never follows.
 */
export type ServerResult<T> = ServerResponse<T> | { kind: 'unreachable' } | { kind: 'redirected' }

/** Options for one JSON POST to the server. */
export interface ServerRequest {
  /** Serialized JSON body. */
  body: string
  /** Device token sent as `Authorization: Bearer`. Only capture routes take one. */
  token?: string
  /** Parse the response body. Capture routes leave it unread so error text never reaches status. */
  readBody?: boolean
  timeoutMs: number
}

/**
 * Sends a JSON POST to a route on the configured server origin.
 *
 * The request omits cookies and the referrer and skips the HTTP cache, so the owner's browser
 * session never rides along with device traffic. Redirects are reported instead of followed,
 * which keeps a device token or pairing proof from reaching any other URL.
 */
export async function postToServer<T = unknown>(
  origin: string,
  path: `/api/${string}`,
  request: ServerRequest,
): Promise<ServerResult<T>> {
  const url = serverUrl(origin, path)
  const headers: Record<string, string> = {
    Accept: 'application/json',
    'Content-Type': 'application/json',
  }
  if (request.token !== undefined) {
    headers.Authorization = `Bearer ${request.token}`
  }
  let response: Response
  try {
    response = await fetch(url, {
      method: 'POST',
      headers,
      body: request.body,
      credentials: 'omit',
      cache: 'no-store',
      redirect: 'manual',
      referrerPolicy: 'no-referrer',
      signal: AbortSignal.timeout(request.timeoutMs),
    })
  } catch {
    return { kind: 'unreachable' }
  }
  if (
    response.type === 'opaqueredirect' ||
    (response.status >= 300 && response.status < 400) ||
    (response.url !== '' && new URL(response.url).origin !== origin)
  ) {
    return { kind: 'redirected' }
  }
  return {
    kind: 'response',
    status: response.status,
    body: request.readBody === true ? await readJsonBody<T>(response) : null,
    retryAfterSeconds: readRetryAfterSeconds(response.headers.get('Retry-After')),
  }
}

/** Parses a JSON body and ignores empty or non-JSON bodies. */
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
