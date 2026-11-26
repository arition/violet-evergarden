/** A request the fake server received, with the fetch options that matter for credential safety. */
export interface ReceivedRequest {
  url: string
  path: string
  authorization: string | null
  body: unknown
  credentials: RequestCredentials | undefined
  redirect: RequestRedirect | undefined
  referrerPolicy: ReferrerPolicy | undefined
  cache: RequestCache | undefined
}

/**
 * How the fake server answers capture uploads: `offline` fails like a dropped connection,
 * `redirect` answers like a proxy redirect that `redirect: 'manual'` exposes, and a number is
 * returned as that HTTP status.
 */
export type CaptureMode = 'online' | 'offline' | 'redirect' | number

/** Synthetic 43-character base64url values in the shape the backend issues. */
export const fixtureApprovalCode = 'A'.repeat(42) + 'a'
export const fixtureRequesterProof = 'P'.repeat(42) + 'p'
export const fixtureDeviceToken = `ve_pat_${'T'.repeat(42)}t`
export const fixtureManualToken = `ve_pat_${'M'.repeat(42)}m`

/**
 * In-memory stand-in for the Violet backend's pairing and device capture routes, used through
 * a stubbed `fetch`. It accepts only the configured origin, so a request anywhere else fails.
 */
export class FakeVioletServer {
  readonly origin: string
  readonly requests: ReceivedRequest[] = []
  /** Capture bodies the server accepted, in arrival order. */
  readonly acceptedCaptures: unknown[] = []
  captureMode: CaptureMode = 'online'
  /** Status override per capture path, checked before `captureMode`. */
  readonly captureStatusByPath = new Map<string, number>()
  retryAfterSeconds: number | null = null
  /** Runs while a capture upload is in flight, before the server answers it. */
  duringCapture: (() => Promise<void>) | null = null
  /** SHA-256 digests of images the server stores; preflight reports these as present. */
  readonly storedImageHashes = new Set<string>()
  /** How preflight answers: like the capture routes, `offline` fails and a number is a status. */
  preflightMode: 'online' | 'offline' | number = 'online'
  /** The screenshot setting preflight reports. */
  visualSnapshotsEnabled = false
  /** Runs after preflight answered, for example to remove a stored image before the upload. */
  afterPreflight: (() => void) | null = null
  isApproved = false
  private isExchanged = false
  private readonly validTokens = new Set<string>([fixtureManualToken])

  constructor(origin = 'https://violet.example.test') {
    this.origin = origin
  }

  /** Forgets the pending pairing, as when it expires, so the next exchange receives `401`. */
  expirePairing() {
    this.isExchanged = true
  }

  /** Revokes a token so the next capture with it receives `401`. */
  revoke(token: string) {
    this.validTokens.delete(token)
  }

  readonly fetch = async (input: RequestInfo | URL, init: RequestInit = {}): Promise<Response> => {
    const url = new URL(input instanceof Request ? input.url : input.toString())
    if (url.origin !== this.origin) {
      throw new TypeError('Failed to fetch')
    }
    const headers = new Headers(init.headers)
    const request: ReceivedRequest = {
      url: url.href,
      path: url.pathname,
      authorization: headers.get('Authorization'),
      body: typeof init.body === 'string' ? JSON.parse(init.body) : null,
      credentials: init.credentials,
      redirect: init.redirect,
      referrerPolicy: init.referrerPolicy,
      cache: init.cache,
    }
    this.requests.push(request)

    switch (url.pathname) {
      case '/api/auth/devices/pair-request':
        return json(200, {
          approvalCode: fixtureApprovalCode,
          requesterProof: fixtureRequesterProof,
          expiresAt: '2099-01-01T00:00:00Z',
        })
      case '/api/auth/devices/pair-exchange': {
        const proof = (request.body as { requesterProof?: string }).requesterProof
        if (proof !== fixtureRequesterProof || this.isExchanged) {
          return new Response(null, { status: 401 })
        }
        if (!this.isApproved) {
          return new Response(null, { status: 202 })
        }
        this.isExchanged = true
        this.validTokens.add(fixtureDeviceToken)
        return json(200, {
          device: {
            id: '00000000-0000-4000-8000-000000000001',
            name: 'Test browser',
            scopes: ['capture'],
            createdAt: '2026-01-01T00:00:00Z',
            revokedAt: null,
          },
          token: fixtureDeviceToken,
        })
      }
      case '/api/ingest/preflight':
        return this.answerPreflight(request)
      case '/api/ingest/webpage':
      case '/api/ingest/image':
        await this.duringCapture?.()
        return this.answerCapture(request)
      default:
        return new Response(null, { status: 404 })
    }
  }

  /** Reports which of the requested image hashes the server stores. */
  private answerPreflight(request: ReceivedRequest): Response {
    if (this.preflightMode === 'offline') {
      throw new TypeError('Failed to fetch')
    }
    if (!this.isAuthorized(request)) {
      return new Response(null, { status: 401 })
    }
    if (typeof this.preflightMode === 'number') {
      return new Response(null, { status: this.preflightMode })
    }
    const hashes = (request.body as { sha256Hashes?: string[] } | null)?.sha256Hashes ?? []
    const response = json(200, {
      images: hashes.map((sha256) => ({ sha256, present: this.storedImageHashes.has(sha256) })),
      urls: [],
      visualSnapshotsEnabled: this.visualSnapshotsEnabled,
    })
    this.afterPreflight?.()
    return response
  }

  /** Answers a capture upload according to the configured mode and token. */
  private answerCapture(request: ReceivedRequest): Response {
    const status = this.captureStatusByPath.get(request.path)
    if (status === undefined && this.captureMode === 'offline') {
      throw new TypeError('Failed to fetch')
    }
    if (status === undefined && this.captureMode === 'redirect') {
      return { type: 'opaqueredirect', status: 0, url: '', headers: new Headers() } as Response
    }
    if (!this.isAuthorized(request)) {
      return new Response(null, { status: 401 })
    }
    const answer = status ?? (typeof this.captureMode === 'number' ? this.captureMode : 200)
    const image = request.body as { sha256?: string | null; bytes?: string | null } | null
    // Like the backend, a reference to an image the server no longer stores is a conflict.
    if (
      answer === 200 &&
      request.path === '/api/ingest/image' &&
      typeof image?.sha256 === 'string' &&
      typeof image.bytes !== 'string' &&
      !this.storedImageHashes.has(image.sha256)
    ) {
      return new Response('{"detail":"private server detail"}', { status: 409 })
    }
    if (answer !== 200) {
      const headers =
        this.retryAfterSeconds === null ? undefined : { 'Retry-After': `${this.retryAfterSeconds}` }
      return new Response('{"detail":"private server detail"}', { status: answer, headers })
    }
    this.acceptedCaptures.push(request.body)
    if (typeof image?.sha256 === 'string') {
      this.storedImageHashes.add(image.sha256)
    }
    return json(200, {
      id: '00000000-0000-4000-8000-000000000002',
      tier: 'Stream',
      expiresAt: null,
    })
  }

  /** Whether the request carries a token the server currently accepts. */
  private isAuthorized(request: ReceivedRequest): boolean {
    const token = request.authorization?.replace(/^Bearer /, '')
    return token !== undefined && this.validTokens.has(token)
  }
}

/** Builds a JSON response. */
function json(status: number, body: unknown): Response {
  return new Response(JSON.stringify(body), {
    status,
    headers: { 'Content-Type': 'application/json' },
  })
}
