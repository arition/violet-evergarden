import { IDBFactory } from 'fake-indexeddb'
import { vi } from 'vitest'
import { fakeBrowser } from 'wxt/testing/fake-browser'
import { BackgroundService } from '@/background/backgroundService'
import type { BackgroundServiceOptions } from '@/background/backgroundService'
import { CaptureOutbox } from '@/background/captureOutbox'
import type { AcceptedEnqueueResult } from '@/background/captureOutbox'
import { ExtensionMetricsStore } from '@/background/extensionMetrics'
import { bindingOf, loadConnection } from '@/background/deviceConnection'
import { OutboxCourier } from '@/background/outboxCourier'
import type {
  CredentialsRejectedEvent,
  DeliveredEvent,
  QuarantinedEvent,
  RetryEvent,
} from '@/background/outboxCourier'
import { isBackgroundRequest } from '@/lib/backgroundMessages'
import type { QueuedCapture } from '@/lib/captureContract'
import type { OutboxLimits } from '@/lib/extensionStatus'
import { isVaultPageSaveRequest } from '@/lib/vaultCapture'
import { FakeVioletServer } from './fakeVioletServer'

/** Origin of the main fake server. */
export const serverOrigin = 'https://violet.example.test'
/** Origin of a second fake server, for switching servers. */
export const otherServerOrigin = 'https://other.example.test'

/** One lifecycle hook call recorded by `BackgroundHarness.observeCourier`. */
export type CourierEvent =
  | { type: 'state'; isDelivering: boolean }
  | ({ type: 'delivered' } & DeliveredEvent)
  | ({ type: 'quarantined' } & QuarantinedEvent)
  | ({ type: 'retry' } & RetryEvent)
  | ({ type: 'credentials-rejected' } & CredentialsRejectedEvent)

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
   * Starts the background over whatever the outbox and metrics databases already hold. `options`
   * overrides service dependencies, such as the screenshot canvas, and `outboxLimits` opens the
   * outbox with custom bounds.
   */
  async start(options: Partial<BackgroundServiceOptions> & { outboxLimits?: OutboxLimits } = {}) {
    const { outboxLimits, ...overrides } = options
    const [outbox, metrics] = await Promise.all([
      overrides.outbox ?? CaptureOutbox.open(this.factory, outboxLimits),
      overrides.metrics ?? ExtensionMetricsStore.open(this.factory, () => this.now),
    ])
    const service = new BackgroundService({
      ...overrides,
      outbox,
      metrics,
      now: overrides.now ?? (() => this.now),
      random: overrides.random ?? (() => 1),
      createPairingId: overrides.createPairingId ?? (() => `pairing-${++this.pairingCount}`),
      createPassiveSessionId:
        overrides.createPassiveSessionId ?? (() => `session-${++this.sessionCount}`),
    })
    return { service, outbox, metrics }
  }

  /**
   * Queues a capture directly into `outbox` under the active pairing without waking the service's
   * own courier. Throws if the service is unpaired or the outbox refuses the capture.
   */
  async enqueueOutbox(
    outbox: CaptureOutbox,
    capture: QueuedCapture,
  ): Promise<AcceptedEnqueueResult> {
    const connection = await loadConnection()
    if (connection === null) {
      throw new Error('Pair the service before queueing captures directly into the outbox.')
    }
    const result = await outbox.enqueue(bindingOf(connection), capture, this.now)
    if (!result.ok) {
      throw new Error(`Expected capture to be queued, got ${result.reason}.`)
    }
    return result
  }

  /**
   * Creates a standalone courier over `outbox` that records every lifecycle hook call in `events`,
   * paired with an `enqueue` helper that bypasses the service's own courier.
   */
  observeCourier(outbox: CaptureOutbox) {
    const events: CourierEvent[] = []
    const courier = new OutboxCourier(
      outbox,
      () => this.now,
      () => 1,
      {
        onDeliveryStateChange: (isDelivering) => {
          events.push({ type: 'state', isDelivering })
        },
        onDelivered: (event) => {
          events.push({ type: 'delivered', ...event })
        },
        onQuarantined: (event) => {
          events.push({ type: 'quarantined', ...event })
        },
        onRetry: (event) => {
          events.push({ type: 'retry', ...event })
        },
        onCredentialsRejected: (event) => {
          events.push({ type: 'credentials-rejected', ...event })
        },
      },
    )
    return {
      courier,
      events,
      enqueue: (capture: QueuedCapture) => this.enqueueOutbox(outbox, capture),
    }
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
