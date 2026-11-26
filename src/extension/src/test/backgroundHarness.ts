import { IDBFactory } from 'fake-indexeddb'
import { vi } from 'vitest'
import { fakeBrowser } from 'wxt/testing/fake-browser'
import { BackgroundService } from '@/background/backgroundService'
import { CaptureOutbox } from '@/background/captureOutbox'
import { isBackgroundRequest } from '@/lib/backgroundMessages'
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
  /** Milliseconds since the epoch, as seen by the background. */
  now = Date.UTC(2026, 0, 1)
  private readonly factory = new IDBFactory()
  private pairingCount = 0

  constructor() {
    vi.spyOn(globalThis, 'fetch').mockImplementation((input, init) => {
      const target = new URL(input instanceof Request ? input.url : input.toString())
      return (target.origin === otherServerOrigin ? this.otherServer : this.server).fetch(
        input,
        init,
      )
    })
    vi.spyOn(fakeBrowser.permissions, 'contains').mockImplementation((async ({ origins = [] }) =>
      origins.every((pattern) => this.grantedOrigins.has(pattern))) as never)
    vi.spyOn(fakeBrowser.permissions, 'request').mockImplementation((async ({ origins = [] }) => {
      origins.forEach((pattern) => this.grantedOrigins.add(pattern))
      return true
    }) as never)
    vi.spyOn(fakeBrowser.permissions, 'remove').mockImplementation((async ({ origins = [] }) => {
      origins.forEach((pattern) => this.grantedOrigins.delete(pattern))
      return true
    }) as never)
  }

  /** Starts the background as a browser would, over whatever the outbox database already holds. */
  async start() {
    const outbox = await CaptureOutbox.open(this.factory)
    const service = new BackgroundService({
      outbox,
      now: () => this.now,
      random: () => 1,
      createPairingId: () => `pairing-${++this.pairingCount}`,
    })
    return { service, outbox }
  }

  /** Routes runtime messages from extension pages to this background service. */
  connectPages(service: BackgroundService) {
    fakeBrowser.runtime.onMessage.addListener((message, _sender, sendResponse) => {
      if (!isBackgroundRequest(message)) {
        return false
      }
      void service.handleRequest(message).then(sendResponse)
      return true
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
