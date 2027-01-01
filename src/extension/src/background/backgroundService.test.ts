import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { fakeBrowser } from 'wxt/testing/fake-browser'
import type { BackgroundReply } from '@/lib/backgroundMessages'
import type { QueuedCapture } from '@/lib/captureContract'
import { emptyExtensionMetrics } from '@/lib/extensionStatus'
import { BackgroundHarness, otherServerOrigin, serverOrigin } from '@/test/backgroundHarness'
import { imageCapture, webpageCapture } from '@/test/captureFixtures'
import {
  fixtureApprovalCode,
  fixtureDeviceToken,
  fixtureManualToken,
  fixtureRequesterProof,
} from '@/test/fakeVioletServer'
import { isExtensionPageSender } from './backgroundService'
import type { BackgroundService } from './backgroundService'
import { utf8ByteLength } from './captureOutbox'
import { restrictLocalStorageToExtensionContexts } from './deviceConnection'
import { OutboxCourier } from './outboxCourier'

describe('device connection storage', () => {
  it('restricts storage.local to extension contexts when the browser supports setAccessLevel', async () => {
    const setAccessLevel = vi
      .fn<(options: { accessLevel: string }) => Promise<void>>()
      .mockResolvedValue(undefined)
    Object.assign(fakeBrowser.storage.local, { setAccessLevel })

    await restrictLocalStorageToExtensionContexts()

    expect(setAccessLevel).toHaveBeenCalledWith({ accessLevel: 'TRUSTED_CONTEXTS' })
    Reflect.deleteProperty(fakeBrowser.storage.local, 'setAccessLevel')
  })

  it('continues cleanly in browsers that do not implement storage.local.setAccessLevel', async () => {
    expect('setAccessLevel' in fakeBrowser.storage.local).toBe(false)

    await expect(restrictLocalStorageToExtensionContexts()).resolves.toBeUndefined()
  })
})

const origin = serverOrigin
const otherOrigin = otherServerOrigin

let harness: BackgroundHarness

beforeEach(() => {
  fakeBrowser.reset()
  harness = new BackgroundHarness()
  harness.grantedOrigins.add(`${origin}/*`)
  harness.grantedOrigins.add(`${otherOrigin}/*`)
})

afterEach(() => {
  vi.restoreAllMocks()
})

async function storedText() {
  return JSON.stringify([
    await fakeBrowser.storage.local.get(null),
    await fakeBrowser.storage.session.get(null),
  ])
}

describe('device pairing', () => {
  it('pairs through owner approval and keeps the proof and token out of pages and tabs', async () => {
    const { service } = await harness.start()
    const replies: BackgroundReply[] = []

    replies.push(
      await service.handleRequest({
        type: 'pairing/start',
        serverUrl: 'violet.example.test',
        deviceName: '  Test browser ',
      }),
    )
    expect(replies[0]?.problem).toBeNull()
    expect(replies[0]?.status.pairing).toMatchObject({
      serverOrigin: origin,
      approvalCode: fixtureApprovalCode,
    })
    expect(harness.server.requests[0]).toMatchObject({
      path: '/api/auth/devices/pair-request',
      body: { name: 'Test browser' },
      credentials: 'omit',
      authorization: null,
    })
    const tabUrls = (await fakeBrowser.tabs.query({})).map((tab) => tab.url)
    expect(tabUrls).toContain(`${origin}/pair#code=${fixtureApprovalCode}`)

    // Before five seconds have passed the background does not ask the server again.
    replies.push(await service.handleRequest({ type: 'pairing/poll' }))
    expect(harness.server.requests).toHaveLength(1)

    harness.now += 5_000
    replies.push(await service.handleRequest({ type: 'pairing/poll' }))
    expect(replies.at(-1)?.status.connection).toBeNull()

    harness.server.isApproved = true
    harness.now += 5_000
    replies.push(await service.handleRequest({ type: 'pairing/poll' }))

    expect(replies.at(-1)?.status.connection).toMatchObject({
      serverOrigin: origin,
      deviceName: 'Test browser',
    })
    expect(replies.at(-1)?.status.pairing).toBeNull()
    const pageVisible = JSON.stringify([replies, tabUrls])
    expect(pageVisible).not.toContain(fixtureRequesterProof)
    expect(pageVisible).not.toContain(fixtureDeviceToken)
    expect(JSON.stringify(await fakeBrowser.storage.local.get(null))).toContain(fixtureDeviceToken)
    expect(await storedText()).not.toContain(fixtureRequesterProof)
  })

  it('shares one exchange between overlapping approval checks', async () => {
    const { service } = await harness.start()
    await service.handleRequest({
      type: 'pairing/start',
      serverUrl: origin,
      deviceName: 'Test browser',
    })
    harness.server.isApproved = true
    harness.now += 5_000

    const replies = await Promise.all([
      service.handleRequest({ type: 'pairing/poll' }),
      service.handleRequest({ type: 'pairing/poll' }),
    ])

    expect(
      harness.server.requests.filter((request) => request.path.endsWith('/pair-exchange')),
    ).toHaveLength(1)
    expect(replies.map((reply) => reply.problem)).toEqual([null, null])
    expect((await service.status()).connection?.serverOrigin).toBe(origin)
  })

  it('ignores a late approval after the owner cancels and starts another pairing', async () => {
    const { service } = await harness.start()
    const request = { type: 'pairing/start', serverUrl: origin, deviceName: 'Laptop' } as const
    await service.handleRequest(request)
    harness.server.isApproved = true
    harness.now += 5_000
    const exchange = harness.server.fetch
    vi.spyOn(harness.server, 'fetch').mockImplementationOnce(async (...args) => {
      const approval = await exchange(...args)
      await service.handleRequest({ type: 'pairing/cancel' })
      await service.handleRequest({ ...request, serverUrl: otherOrigin })
      return approval
    })

    const reply = await service.handleRequest({ type: 'pairing/poll' })

    expect(reply.status.connection).toBeNull()
    expect(reply.status.pairing?.serverOrigin).toBe(otherOrigin)
    harness.otherServer.isApproved = true
    harness.now += 5_000
    const next = await service.handleRequest({ type: 'pairing/poll' })
    expect(next.status.connection?.serverOrigin).toBe(otherOrigin)
  })

  it('reports a pairing that expired before approval', async () => {
    const { service } = await harness.start()
    await service.handleRequest({
      type: 'pairing/start',
      serverUrl: origin,
      deviceName: 'Test browser',
    })
    harness.server.expirePairing()
    harness.now += 5_000

    const reply = await service.handleRequest({ type: 'pairing/poll' })

    expect(reply.problem).toBe('expired')
    expect(reply.status.pairing).toBeNull()
    expect(reply.status.connection).toBeNull()
  })

  it('contacts no server without HTTPS and the browser’s access grant', async () => {
    const { service } = await harness.start()
    harness.grantedOrigins.clear()

    const plainHttp = await service.handleRequest({
      type: 'pairing/start',
      serverUrl: 'http://violet.example.test',
      deviceName: 'Test browser',
    })
    const notGranted = await service.handleRequest({
      type: 'pairing/start',
      serverUrl: origin,
      deviceName: 'Test browser',
    })

    expect(plainHttp.problem).toBe('invalid-server')
    expect(notGranted.problem).toBe('permission-missing')
    expect(harness.server.requests).toHaveLength(0)
  })

  it('saves a manual token only after the server accepts it', async () => {
    const { service } = await harness.start()

    const rejected = await service.handleRequest({
      type: 'token/save',
      serverUrl: origin,
      deviceName: 'Laptop',
      token: fixtureDeviceToken,
    })
    expect(rejected.problem).toBe('token-rejected')
    expect(rejected.status.connection).toBeNull()

    const request = {
      type: 'token/save',
      serverUrl: origin,
      deviceName: 'Laptop',
      token: ` ${fixtureManualToken} `,
    } as const
    const accepted = await service.handleRequest(request)

    expect(accepted.problem).toBeNull()
    expect(accepted.status.connection).toMatchObject({ serverOrigin: origin, deviceName: 'Laptop' })
    expect(harness.server.requests.at(-1)).toMatchObject({
      path: '/api/ingest/preflight',
      authorization: `Bearer ${fixtureManualToken}`,
      body: {},
    })
    expect(JSON.stringify(accepted)).not.toContain(fixtureManualToken)

    // A successful verification cannot undo a disconnect in another settings tab.
    const verify = harness.server.fetch
    vi.spyOn(harness.server, 'fetch').mockImplementationOnce(async (...args) => {
      const response = await verify(...args)
      await service.handleRequest({ type: 'disconnect' })
      return response
    })
    expect((await service.handleRequest(request)).status.connection).toBeNull()
  })

  it('accepts requests only from the extension’s own pages', () => {
    const extensionId = fakeBrowser.runtime.id

    expect(
      isExtensionPageSender({ id: extensionId, url: fakeBrowser.runtime.getURL('/options.html') }),
    ).toBe(true)
    expect(isExtensionPageSender({ id: extensionId, url: 'https://example.com/article' })).toBe(
      false,
    )
    expect(isExtensionPageSender({ id: 'another-extension', url: 'chrome-extension://x/' })).toBe(
      false,
    )
  })
})

describe('offline outbox delivery', () => {
  it('keeps captures queued while the server is unreachable and sends them in order after a restart', async () => {
    const first = await harness.start()
    await harness.pair(first.service)
    harness.server.captureMode = 'offline'

    const capturedAt = new Date(harness.now).toISOString()
    await first.service.queueCapture(webpageCapture(1))
    await first.service.queueCapture(imageCapture(2))
    await first.service.queueCapture(webpageCapture(3))
    await first.service.resume()

    const offline = await first.service.status()
    expect(offline.outbox.pending).toBe(3)
    expect(offline.delivery).toMatchObject({
      problem: 'unreachable',
      nextAttemptAt: harness.now + 30_000,
    })
    expect(harness.server.acceptedCaptures).toHaveLength(0)

    // The browser restarts: memory and session storage are gone, and alarms may be dropped.
    first.outbox.close()
    await fakeBrowser.storage.session.clear()
    await fakeBrowser.alarms.clearAll()
    const second = await harness.start()
    await second.service.resume()

    const [alarm] = await fakeBrowser.alarms.getAll()
    expect(alarm?.scheduledTime).toBe(offline.delivery?.nextAttemptAt)

    harness.server.captureMode = 'online'
    harness.now = alarm?.scheduledTime ?? harness.now
    await second.service.handleAlarm(alarm?.name ?? '')

    const captureId = expect.any(String)
    expect(harness.server.acceptedCaptures).toEqual([
      { ...webpageCapture(1).request, captureId, capturedAt },
      { ...imageCapture(2).request, captureId, capturedAt },
      { ...webpageCapture(3).request, captureId, capturedAt },
    ])
    expect(harness.server.acceptedCaptures[0]).toEqual(harness.captureRequests()[0]?.body)
    const ids = harness.server.acceptedCaptures.map(
      (capture) => (capture as { captureId: string }).captureId,
    )
    expect(new Set(ids).size).toBe(3)
    const delivered = await second.service.status()
    expect(delivered.outbox).toMatchObject({ pending: 0, entryCount: 0 })
    expect(delivered.delivery).toBeNull()
    expect(await fakeBrowser.alarms.getAll()).toEqual([])
    expect(harness.captureRequests().at(-1)).toMatchObject({
      authorization: `Bearer ${fixtureDeviceToken}`,
      credentials: 'omit',
      redirect: 'manual',
      referrerPolicy: 'no-referrer',
      cache: 'no-store',
    })
  })

  it('backs off between failed attempts and honours Retry-After', async () => {
    const { service } = await harness.start()
    await harness.pair(service)
    harness.server.captureMode = 'offline'
    let recoveryAlarm: string | undefined
    harness.server.duringCapture = async () => {
      recoveryAlarm = (await fakeBrowser.alarms.getAll())[0]?.name
    }
    await service.queueCapture(webpageCapture(1))
    await service.resume()
    expect(recoveryAlarm).toBeDefined()
    const delays: Array<number | null | undefined> = []
    const nextDelay = async () => {
      const status = await service.status()
      return status.delivery?.nextAttemptAt === undefined || status.delivery.nextAttemptAt === null
        ? null
        : status.delivery.nextAttemptAt - harness.now
    }
    delays.push(await nextDelay())

    // Neither a restart nor a stale recovery alarm may bypass backoff.
    await service.resume()
    await service.handleAlarm(recoveryAlarm!)
    expect(harness.captureRequests()).toHaveLength(1)

    await service.deliverNow()
    delays.push(await nextDelay())
    await service.deliverNow()
    delays.push(await nextDelay())

    harness.server.captureMode = 503
    harness.server.retryAfterSeconds = 600
    await service.deliverNow()
    delays.push(await nextDelay())

    expect(delays).toEqual([30_000, 60_000, 120_000, 600_000])
    expect((await service.status()).delivery?.problem).toBe('busy')
  })

  it('stops using a revoked token and holds queued captures until the owner sends them', async () => {
    const { service } = await harness.start()
    await harness.pair(service)
    harness.server.revoke(fixtureDeviceToken)

    await service.queueCapture(webpageCapture(1))
    await service.queueCapture(webpageCapture(2))
    await service.resume()

    const revoked = await service.status()
    expect(revoked.connection).toBeNull()
    expect(revoked.issue).toMatchObject({ kind: 'credentials-rejected', serverOrigin: origin })
    expect(revoked.outbox.held).toEqual([{ serverOrigin: origin, count: 2 }])
    expect(revoked.delivery).toBeNull()
    expect(await fakeBrowser.alarms.getAll()).toEqual([])
    expect(await storedText()).not.toContain(fixtureDeviceToken)
    expect(harness.captureRequests()).toHaveLength(1)

    await service.handleRequest({
      type: 'token/save',
      serverUrl: origin,
      deviceName: 'Test browser',
      token: fixtureManualToken,
    })
    await service.resume()
    expect(harness.server.acceptedCaptures).toEqual([])

    const adopted = await service.handleRequest({ type: 'outbox/adopt-held', serverOrigin: origin })

    expect(adopted.problem).toBeNull()
    expect(harness.server.acceptedCaptures).toMatchObject([
      webpageCapture(1).request,
      webpageCapture(2).request,
    ])
    expect(harness.server.acceptedCaptures[0]).toEqual(harness.captureRequests()[0]?.body)
    expect(harness.captureRequests().at(-1)?.authorization).toBe(`Bearer ${fixtureManualToken}`)
  })

  it('never sends captures queued for one server to another server', async () => {
    const { service } = await harness.start()
    await harness.pair(service)
    harness.server.captureMode = 'offline'
    await service.queueCapture(webpageCapture(1))
    await service.resume()

    await service.handleRequest({
      type: 'token/save',
      serverUrl: otherOrigin,
      deviceName: 'Test browser',
      token: fixtureManualToken,
    })
    await service.deliverNow()
    const adopt = await service.handleRequest({ type: 'outbox/adopt-held', serverOrigin: origin })

    expect(adopt.problem).toBe('not-connected')
    expect(harness.captureRequests(harness.otherServer)).toHaveLength(0)
    expect(adopt.status.outbox.held).toEqual([{ serverOrigin: origin, count: 1 }])
    expect(harness.grantedOrigins.has(`${origin}/*`)).toBe(false)

    await service.handleRequest({ type: 'outbox/discard-held', serverOrigin: origin })
    expect((await service.status()).outbox.entryCount).toBe(0)
  })

  it('does not follow a redirect and keeps the capture queued', async () => {
    const { service } = await harness.start()
    await harness.pair(service)
    harness.server.captureMode = 'redirect'

    await service.queueCapture(webpageCapture(1))
    await service.resume()

    const status = await service.status()
    expect(status.delivery?.problem).toBe('redirected')
    expect(status.outbox.pending).toBe(1)
    expect(harness.captureRequests()).toHaveLength(1)
    expect(harness.server.acceptedCaptures).toEqual([])
  })

  it('quarantines a capture the server refuses and keeps sending the rest', async () => {
    const { service } = await harness.start()
    await harness.pair(service)
    harness.server.captureStatusByPath.set('/api/ingest/image', 400)

    await service.queueCapture(imageCapture(1))
    await service.queueCapture(webpageCapture(2))
    await service.resume()

    const status = await service.status()
    expect(harness.server.acceptedCaptures).toMatchObject([webpageCapture(2).request])
    expect(status.outbox.quarantined).toEqual([{ reason: 'invalid', count: 1 }])
    expect(status.outbox.pending).toBe(0)
    expect(JSON.stringify(status)).not.toContain('private server detail')

    const discarded = await service.handleRequest({ type: 'outbox/discard-quarantined' })
    expect(discarded.status.outbox.entryCount).toBe(0)
  })

  it('sends each capture once when deliveries overlap', async () => {
    const { service } = await harness.start()
    await harness.pair(service)
    harness.server.captureMode = 'offline'
    for (let index = 1; index <= 3; index += 1) {
      await service.queueCapture(webpageCapture(index))
    }
    await service.resume()
    harness.server.captureMode = 'online'
    const offlineAttempts = harness.captureRequests().length

    await Promise.all([service.deliverNow(), service.deliverNow(), service.resume()])

    expect(harness.captureRequests()).toHaveLength(offlineAttempts + 3)
    expect(harness.server.acceptedCaptures).toHaveLength(3)
  })

  it('stops sending when the owner disconnects during delivery', async () => {
    const { service } = await harness.start()
    await harness.pair(service)
    harness.server.captureMode = 'offline'
    await service.queueCapture(webpageCapture(1))
    await service.queueCapture(webpageCapture(2))
    await service.resume()
    harness.server.captureMode = 'online'
    const offlineAttempts = harness.captureRequests().length
    harness.server.duringCapture = async () => {
      harness.server.duringCapture = null
      await service.handleRequest({ type: 'disconnect' })
    }

    await service.deliverNow()

    expect(harness.captureRequests()).toHaveLength(offlineAttempts + 1)
    expect((await service.status()).outbox.held).toEqual([{ serverOrigin: origin, count: 1 }])
  })

  it('waits for the owner when the browser withdraws access to the server', async () => {
    const { service } = await harness.start()
    await harness.pair(service)
    harness.grantedOrigins.delete(`${origin}/*`)

    await service.queueCapture(webpageCapture(1))
    await service.resume()
    expect((await service.status()).delivery).toMatchObject({
      problem: 'permission-missing',
      nextAttemptAt: null,
    })
    expect(harness.captureRequests()).toHaveLength(0)

    harness.grantedOrigins.add(`${origin}/*`)
    await service.deliverNow()

    expect(harness.server.acceptedCaptures).toMatchObject([webpageCapture(1).request])
  })

  it('reports syncing only while an upload is in flight', async () => {
    const { service } = await harness.start()
    await harness.pair(service)
    const syncingDuringUpload: boolean[] = []
    harness.server.duringCapture = async () => {
      syncingDuringUpload.push((await service.status()).syncing)
    }

    expect((await service.status()).syncing).toBe(false)
    await service.queueCapture(webpageCapture(1))
    await service.deliverNow()

    expect(syncingDuringUpload).toEqual([true])
    expect((await service.status()).syncing).toBe(false)
    expect(harness.server.acceptedCaptures).toHaveLength(1)
  })

  it('tells observers when a drain starts, what it delivered, and when it settles', async () => {
    const { service, outbox } = await harness.start()
    await harness.pair(service)
    const observed = harness.observeCourier(outbox)
    const queued = await observed.enqueue(webpageCapture(1))
    const duringUpload: boolean[] = []
    harness.server.duringCapture = async () => {
      duringUpload.push(observed.courier.isDelivering)
    }

    expect(observed.courier.isDelivering).toBe(false)
    await observed.courier.deliver()

    expect(duringUpload).toEqual([true])
    expect(observed.courier.isDelivering).toBe(false)
    expect(observed.events).toEqual([
      { type: 'state', isDelivering: true },
      {
        type: 'delivered',
        delivery: expect.objectContaining({
          seq: queued.seq,
          activityId: queued.activityId,
          kind: 'webpage',
          tier: 'Stream',
          byteSize: queued.byteSize,
        }),
        deduped: false,
        bytesSent: queued.byteSize,
        savedBytes: 0,
        at: harness.now,
      },
      { type: 'state', isDelivering: false },
    ])
  })

  it('tells observers about a transient failure and keeps the capture queued', async () => {
    const { service, outbox } = await harness.start()
    await harness.pair(service)
    harness.server.captureMode = 503
    const observed = harness.observeCourier(outbox)
    await observed.enqueue(webpageCapture(1))

    await observed.courier.deliver()

    expect(observed.events).toEqual([
      { type: 'state', isDelivering: true },
      {
        type: 'retry',
        delivery: expect.objectContaining({ kind: 'webpage' }),
        problem: 'busy',
        at: harness.now,
      },
      { type: 'state', isDelivering: false },
    ])
    expect((await service.status()).outbox.pending).toBe(1)
  })

  it('tells observers about a refused capture and the capture delivered after it', async () => {
    const { service, outbox } = await harness.start()
    await harness.pair(service)
    harness.server.captureStatusByPath.set('/api/ingest/image', 415)
    const observed = harness.observeCourier(outbox)
    await observed.enqueue(imageCapture(1))
    await observed.enqueue(webpageCapture(2))

    await observed.courier.deliver()

    expect(observed.events).toMatchObject([
      { type: 'state', isDelivering: true },
      {
        type: 'quarantined',
        delivery: { kind: 'image', tier: 'Vault' },
        reason: 'unsupported',
        at: harness.now,
      },
      { type: 'delivered', delivery: { kind: 'webpage' } },
      { type: 'state', isDelivering: false },
    ])
    expect((await service.status()).outbox.quarantined).toEqual([
      { reason: 'unsupported', count: 1 },
    ])
  })

  it('tells observers when the server rejects the Device Token', async () => {
    const { service, outbox } = await harness.start()
    await harness.pair(service)
    harness.server.revoke(fixtureDeviceToken)
    const observed = harness.observeCourier(outbox)
    await observed.enqueue(webpageCapture(1))

    await observed.courier.deliver()

    expect(observed.events).toEqual([
      { type: 'state', isDelivering: true },
      { type: 'credentials-rejected', at: harness.now },
      { type: 'state', isDelivering: false },
    ])
    expect((await service.status()).connection).toBeNull()
  })

  it('keeps delivering when an observer throws', async () => {
    const { service, outbox } = await harness.start()
    await harness.pair(service)
    await harness.enqueueOutbox(outbox, webpageCapture(1))
    await harness.enqueueOutbox(outbox, webpageCapture(2))
    const courier = new OutboxCourier(
      outbox,
      () => harness.now,
      () => 1,
      {
        onDeliveryStateChange: () => {
          throw new Error('observer failed')
        },
        onDelivered: () => Promise.reject(new Error('observer failed')),
      },
    )

    await expect(courier.deliver()).resolves.toBeUndefined()

    expect(harness.server.acceptedCaptures).toMatchObject([
      webpageCapture(1).request,
      webpageCapture(2).request,
    ])
    expect(courier.isDelivering).toBe(false)
    expect((await service.status()).outbox.entryCount).toBe(0)
  })

  it('refuses captures while no server is connected', async () => {
    const { service } = await harness.start()

    expect(await service.queueCapture(webpageCapture(1))).toEqual({
      ok: false,
      reason: 'not-connected',
    })
    expect((await service.status()).outbox.entryCount).toBe(0)
  })
})

describe('local capture and delivery metrics', () => {
  /** A passive viewport image carrying its hash, as the observer queues it. */
  function viewportImage(sha256: string): QueuedCapture {
    return {
      kind: 'image',
      request: {
        tier: 'Stream',
        sha256,
        bytes: btoa('synthetic viewport image'),
        url: 'https://images.example.com/cat.png',
        sourcePageUrl: 'https://example.com/gallery?token=secret#top',
        title: 'Gallery',
      },
    }
  }

  /** Queues a capture through the service and returns the accepted outbox metadata. */
  async function enqueueCapture(service: BackgroundService, capture: QueuedCapture) {
    const result = await service.queueCapture(capture)
    if (!result.ok) {
      throw new Error(`Expected the capture to be queued, got ${result.reason}.`)
    }
    return result
  }

  it('counts queued and delivered captures, preflight savings, and updates activity in place', async () => {
    const { service } = await harness.start()
    await harness.pair(service)
    const storedHash = 'a'.repeat(64)
    harness.server.storedImageHashes.add(storedHash)
    harness.server.captureMode = 'offline'
    const capturedAt = harness.now

    const page = await enqueueCapture(service, webpageCapture(1))
    const image = await enqueueCapture(service, viewportImage(storedHash))
    await service.resume()

    const waiting = (await service.status()).metrics
    expect(waiting.today.queued.stream).toEqual({ webpage: 1, image: 1 })
    expect(waiting.today.retries).toBe(1)
    expect(waiting.recent.map((item) => [item.id, item.outcome])).toEqual([
      [image.activityId, 'queued'],
      [page.activityId, 'queued'],
    ])

    harness.server.captureMode = 'online'
    harness.now += 60_000
    await service.deliverNow()

    const { metrics } = await service.status()
    const uploads = harness.server.acceptedCaptures.map((body) =>
      utf8ByteLength(JSON.stringify(body)),
    )
    const bytesUploaded = uploads.reduce((total, size) => total + size, 0)
    for (const counters of [metrics.today, metrics.allTime]) {
      expect(counters).toMatchObject({
        queued: { stream: { webpage: 1, image: 1 }, vault: { webpage: 0, image: 0 } },
        delivered: { stream: { webpage: 1, image: 1 }, vault: { webpage: 0, image: 0 } },
        dedupHits: 1,
        bytesUploaded,
        bytesSaved: image.byteSize - (uploads[1] ?? 0),
        retries: 1,
        quarantined: 0,
        dropped: 0,
      })
    }
    expect(metrics.today.bytesSaved).toBeGreaterThan(0)
    expect(metrics.lastCapturedAt).toBe(capturedAt)
    expect(metrics.lastDeliveredAt).toBe(harness.now)
    expect(metrics.recent).toMatchObject([
      {
        id: image.activityId,
        tier: 'Stream',
        kind: 'image',
        host: 'example.com',
        outcome: 'deduped',
        savedBytes: metrics.today.bytesSaved,
        createdAt: capturedAt,
        updatedAt: harness.now,
      },
      { id: page.activityId, kind: 'webpage', outcome: 'delivered', title: 'Synthetic article 1' },
    ])
    expect(JSON.stringify(metrics)).not.toMatch(/secret|gallery|readableMarkdown|Fixture text/)
  })

  it('counts captures the server refuses', async () => {
    const { service } = await harness.start()
    await harness.pair(service)
    harness.server.captureStatusByPath.set('/api/ingest/image', 413)

    const refused = await enqueueCapture(service, imageCapture(1))
    await enqueueCapture(service, webpageCapture(2))
    await service.resume()

    const { metrics } = await service.status()
    expect(metrics.today).toMatchObject({
      queued: { vault: { image: 1 }, stream: { webpage: 1 } },
      delivered: { vault: { image: 0 }, stream: { webpage: 1 } },
      quarantined: 1,
    })
    expect(metrics.recent).toMatchObject([
      { kind: 'webpage', outcome: 'delivered' },
      { id: refused.activityId, tier: 'Vault', outcome: 'quarantined', reason: 'too-large' },
    ])
  })

  it('counts captures refused locally because the outbox is full or the capture is too large', async () => {
    const { service } = await harness.start({
      outboxLimits: { maxEntries: 1, maxEntryBytes: 2_000, maxTotalBytes: 1_000_000 },
    })
    await harness.pair(service)
    harness.server.captureMode = 'offline'
    const oversized: QueuedCapture = {
      kind: 'webpage',
      request: {
        tier: 'Stream',
        url: 'https://example.com/articles/3',
        title: 'Synthetic article 3',
        readableMarkdown: 'Long synthetic text. '.repeat(200),
      },
    }

    await enqueueCapture(service, webpageCapture(1))
    const full = await service.queueCapture(webpageCapture(2))
    const tooLarge = await service.queueCapture(oversized)

    expect(full).toEqual({ ok: false, reason: 'full', byteSize: expect.any(Number) })
    expect(tooLarge).toEqual({ ok: false, reason: 'too-large', byteSize: expect.any(Number) })
    const { metrics } = await service.status()
    expect(metrics.today.dropped).toBe(2)
    expect(metrics.allTime.dropped).toBe(2)
    expect(metrics.recent).toMatchObject([
      {
        outcome: 'dropped',
        reason: 'too-large',
        byteSize: 'byteSize' in tooLarge ? tooLarge.byteSize : undefined,
      },
      { outcome: 'dropped', reason: 'outbox-full', title: 'Synthetic article 2' },
      { outcome: 'queued', title: 'Synthetic article 1' },
    ])
  })

  it('keeps metrics across a disconnect, pairing again, and restarts until reset', async () => {
    const first = await harness.start()
    await harness.pair(first.service)
    await enqueueCapture(first.service, webpageCapture(1))
    await first.service.resume()
    const delivered = (await first.service.status()).metrics
    expect(delivered.today.delivered.stream.webpage).toBe(1)

    const disconnected = await first.service.handleRequest({ type: 'disconnect' })
    expect(disconnected.status.metrics).toEqual(delivered)

    first.outbox.close()
    first.metrics.close()
    const second = await harness.start()
    expect((await second.service.status()).metrics).toEqual(delivered)

    // Disconnecting released the server host grant, so grant it again before re-pairing.
    harness.grantedOrigins.add(`${origin}/*`)
    const paired = await second.service.handleRequest({
      type: 'token/save',
      serverUrl: origin,
      deviceName: 'Test browser',
      token: fixtureManualToken,
    })
    expect(paired.status.metrics).toEqual(delivered)
    await enqueueCapture(second.service, webpageCapture(2))
    await second.service.resume()
    const afterPairing = (await second.service.status()).metrics
    expect(afterPairing.allTime.delivered.stream.webpage).toBe(2)
    expect(afterPairing.recent).toHaveLength(2)

    harness.now += 60_000
    const reset = await second.service.handleRequest({ type: 'metrics/reset' })

    expect(reset.problem).toBeNull()
    expect(reset.status.metrics).toEqual(emptyExtensionMetrics(harness.now))
    second.outbox.close()
    second.metrics.close()

    const third = await harness.start()
    expect((await third.service.status()).metrics).toEqual(emptyExtensionMetrics(harness.now))
    third.outbox.close()
    third.metrics.close()
  })
})
