import { IDBFactory } from 'fake-indexeddb'
import { vi } from 'vitest'
import { fakeBrowser } from 'wxt/testing/fake-browser'
import { BackgroundService } from '@/background/backgroundService'
import type { BackgroundServiceOptions } from '@/background/backgroundService'
import { CaptureOutbox } from '@/background/captureOutbox'
import { isBackgroundRequest } from '@/lib/backgroundMessages'
import { isVaultPageSaveRequest } from '@/lib/vaultCapture'
import { FakeVioletServer } from './fakeVioletServer'

/** Origin of the main fake server. */
export const serverOrigin = 'https://violet.example.test'
/** Origin of a second fake server, for switching servers. */
export const otherServerOrigin = 'https://other.example.test'

/**
 * Test double for the extension background: fake servers behind a stubbed `fetch`, browser
 * permission grants, an in-memory IndexedDB that survives simulated restarts, and a clock.
 * Create it in `beforeEach` after `fakeBrowser.reset()`, and restore mocks in `afterEach`.
 */
export class BackgroundHarness {
  readonly server = new FakeVioletServer(serverOrigin)
  readonly otherServer = new FakeVioletServer(otherServerOrigin)
  /** Host permission patterns the browser currently grants. */
  readonly grantedOrigins = new Set<string>()
  /**
   * Synthetic web resources that pages fetch, by URL. Each answer receives the fetch options,
   * so tests can check how an image was requested. A missing URL fails like a network error.
   */
  readonly webResources = new Map<string, (init: RequestInit) => Response>()
  /** Fetch options of every request made to `webResources`, in order. */
  readonly webRequests: Array<{ url: string; init: RequestInit }> = []
  /** Milliseconds since the epoch, as seen by the background. */
  now = Date.UTC(2026, 0, 1)
  private readonly factory = new IDBFactory()
  private pairingCount = 0
  private sessionCount = 0

  constructor() {
    vi.spyOn(globalThis, 'fetch').mockImplementation(async (input, init = {}) => {
      const target = new URL(input instanceof Request ? input.url : input.toString())
      if (target.origin !== serverOrigin && target.origin !== otherServerOrigin) {
        this.webRequests.push({ url: target.href, init })
        const answer = this.webResources.get(target.href)
        if (answer === undefined) {
          throw new TypeError('Failed to fetch')
        }
        return answer(init)
      }
      return (target.origin === otherServerOrigin ? this.otherServer : this.server).fetch(
        input,
        init,
      )
    })
    vi.spyOn(fakeBrowser.permissions, 'contains').mockImplementation((async ({ origins = [] }) =>
      origins.every((pattern) => this.isGranted(pattern))) as never)
    vi.spyOn(fakeBrowser.permissions, 'request').mockImplementation((async ({ origins = [] }) => {
      origins.forEach((pattern) => this.grantedOrigins.add(pattern))
      return true
    }) as never)
    vi.spyOn(fakeBrowser.permissions, 'remove').mockImplementation((async ({ origins = [] }) => {
      origins.forEach((pattern) => this.grantedOrigins.delete(pattern))
      return true
    }) as never)
  }

  /** Grants the optional access to every `http:` and `https:` site that passive capture needs. */
  grantWebsiteAccess() {
    this.grantedOrigins.add('http://*/*')
    this.grantedOrigins.add('https://*/*')
  }

  /** Whether a pattern is granted directly or covered by a granted all-sites pattern for its scheme. */
  private isGranted(pattern: string): boolean {
    const scheme = pattern.split('://')[0]
    return this.grantedOrigins.has(pattern) || this.grantedOrigins.has(`${scheme}://*/*`)
  }

  /**
   * Starts the background as a browser would, over whatever the outbox database already holds.
   * `options` overrides service dependencies, such as the screenshot canvas.
   */
  async start(options: Partial<BackgroundServiceOptions> = {}) {
    const outbox = await CaptureOutbox.open(this.factory)
    const service = new BackgroundService({
      outbox,
      now: () => this.now,
      random: () => 1,
      createPairingId: () => `pairing-${++this.pairingCount}`,
      createPassiveSessionId: () => `session-${++this.sessionCount}`,
      ...options,
    })
    return { service, outbox }
  }

  /** Routes runtime messages from extension pages to this background service. */
  connectPages(service: BackgroundService) {
    fakeBrowser.runtime.onMessage.addListener((message, _sender, sendResponse) => {
      if (isBackgroundRequest(message)) {
        void service.handleRequest(message).then(sendResponse)
        return true
      }
      if (isVaultPageSaveRequest(message)) {
        void service.vault.savePage(message).then(sendResponse)
        return true
      }
      return false
    })
  }

  /** Runs the approval ceremony with the main fake server. */
  async pair(service: BackgroundService) {
    this.grantedOrigins.add(`${serverOrigin}/*`)
    await service.handleRequest({
      type: 'pairing/start',
      serverUrl: serverOrigin,
      deviceName: 'Test browser',
    })
    this.server.isApproved = true
    this.now += 5_000
    return service.handleRequest({ type: 'pairing/poll' })
  }

  /** Capture uploads a fake server received, accepted or not. */
  captureRequests(target: FakeVioletServer = this.server) {
    return target.requests.filter(
      (request) => request.path === '/api/ingest/webpage' || request.path === '/api/ingest/image',
    )
  }
}
