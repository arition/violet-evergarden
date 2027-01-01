import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { fakeBrowser } from 'wxt/testing/fake-browser'
import type { QueuedCapture } from '@/lib/captureContract'
import { BackgroundHarness } from '@/test/backgroundHarness'
import { webpageCapture } from '@/test/captureFixtures'
import type { BackgroundService } from './backgroundService'
import { utf8ByteLength, type CaptureOutbox } from './captureOutbox'

const storedHash = 'a'.repeat(64)
const newHash = 'b'.repeat(64)

let harness: BackgroundHarness
let service: BackgroundService
let outbox: CaptureOutbox

beforeEach(async () => {
  fakeBrowser.reset()
  harness = new BackgroundHarness()
  ;({ service, outbox } = await harness.start())
  await harness.pair(service)
  harness.server.storedImageHashes.add(storedHash)
})

afterEach(() => {
  vi.restoreAllMocks()
})

/** A passive viewport image capture carrying its hash and synthetic bytes. */
function viewportImage(sha256: string, index = 1): QueuedCapture {
  return {
    kind: 'image',
    request: {
      tier: 'Stream',
      sha256,
      bytes: btoa(`synthetic image ${index}`),
      url: `https://images.example.com/${index}.png`,
      sourcePageUrl: 'https://example.com/gallery',
      title: 'Gallery',
    },
  }
}

/** Image uploads the server received, accepted or not, as `{ sha256, hasBytes }`. */
function imageUploads() {
  return harness
    .captureRequests()
    .filter((request) => request.path === '/api/ingest/image')
    .map((request) => {
      const body = request.body as { sha256: string; bytes: string | null }
      return { sha256: body.sha256, hasBytes: typeof body.bytes === 'string' }
    })
}

/** UTF-8 byte length of a parsed JSON request body. */
function jsonByteLength(body: unknown): number {
  return utf8ByteLength(JSON.stringify(body))
}

describe('bytes reported for image delivery', () => {
  it('reports the hash-only body as sent and the skipped bytes as saved', async () => {
    const observed = harness.observeCourier(outbox)
    const queued = await observed.enqueue(viewportImage(storedHash))
    await observed.courier.deliver()

    const reference = harness.captureRequests()[0]?.body
    expect(reference).toMatchObject({ sha256: storedHash, bytes: null })
    const referenceBytes = jsonByteLength(reference)
    expect(referenceBytes).toBeLessThan(queued.byteSize)
    expect(observed.events.filter((event) => event.type === 'delivered')).toEqual([
      {
        type: 'delivered',
        delivery: expect.objectContaining({ kind: 'image', byteSize: queued.byteSize }),
        deduped: true,
        bytesSent: referenceBytes,
        savedBytes: queued.byteSize - referenceBytes,
        at: harness.now,
      },
    ])
  })

  it('reports the full body and no savings when the server does not store the image', async () => {
    const observed = harness.observeCourier(outbox)
    const queued = await observed.enqueue(viewportImage(newHash))
    await observed.courier.deliver()

    expect(jsonByteLength(harness.captureRequests()[0]?.body)).toBe(queued.byteSize)
    expect(observed.events.filter((event) => event.type === 'delivered')).toMatchObject([
      { deduped: false, bytesSent: queued.byteSize, savedBytes: 0 },
    ])
  })

  it('reports the full body and no savings after a 409 fallback', async () => {
    harness.server.afterPreflight = () => harness.server.storedImageHashes.delete(storedHash)
    const observed = harness.observeCourier(outbox)
    const queued = await observed.enqueue(viewportImage(storedHash))
    await observed.courier.deliver()

    expect(imageUploads()).toEqual([
      { sha256: storedHash, hasBytes: false },
      { sha256: storedHash, hasBytes: true },
    ])
    expect(observed.events.filter((event) => event.type === 'delivered')).toMatchObject([
      { deduped: false, bytesSent: queued.byteSize, savedBytes: 0 },
    ])
  })
})

describe('preflight before image upload', () => {
  it('sends only the hash for an image the server already stores', async () => {
    await service.queueCapture(viewportImage(storedHash))
    await service.deliverNow()

    expect(imageUploads()).toEqual([{ sha256: storedHash, hasBytes: false }])
    expect(harness.server.acceptedCaptures).toMatchObject([
      { ...viewportImage(storedHash).request, bytes: null },
    ])
    const preflight = harness.server.requests.find(
      (request) => request.path === '/api/ingest/preflight',
    )
    expect(preflight?.body).toEqual({ sha256Hashes: [storedHash], canonicalUrls: [] })
    expect((await service.status()).outbox.entryCount).toBe(0)
  })

  it('sends the bytes for an image the server does not store', async () => {
    await service.queueCapture(viewportImage(newHash))
    await service.deliverNow()

    expect(imageUploads()).toEqual([{ sha256: newHash, hasBytes: true }])
    expect(harness.server.acceptedCaptures).toMatchObject([viewportImage(newHash).request])
  })

  it.each([
    ['unreachable', 'offline' as const],
    ['failing', 500],
    ['refusing the request', 400],
  ])('sends the bytes when preflight is %s', async (_name, mode) => {
    harness.server.preflightMode = mode

    await service.queueCapture(viewportImage(storedHash))
    await service.deliverNow()

    expect(imageUploads()).toEqual([{ sha256: storedHash, hasBytes: true }])
    expect((await service.status()).outbox.entryCount).toBe(0)
  })

  it('resends the bytes when the stored image disappears between preflight and upload', async () => {
    harness.server.afterPreflight = () => harness.server.storedImageHashes.delete(storedHash)

    await service.queueCapture(viewportImage(storedHash))
    await service.deliverNow()

    expect(imageUploads()).toEqual([
      { sha256: storedHash, hasBytes: false },
      { sha256: storedHash, hasBytes: true },
    ])
    expect(harness.server.acceptedCaptures).toMatchObject([viewportImage(storedHash).request])
    const [reference, full] = harness.captureRequests()
    expect(reference?.body).toEqual({ ...(full?.body as object), bytes: null })
    const status = await service.status()
    expect(status.outbox).toMatchObject({ entryCount: 0, quarantined: [] })
  })

  it('keeps queued captures in order while offline and deduplicates once the server is back', async () => {
    harness.server.captureMode = 'offline'
    harness.server.preflightMode = 'offline'
    await service.queueCapture(webpageCapture(1))
    await service.queueCapture(viewportImage(storedHash, 2))
    await service.queueCapture(viewportImage(newHash, 3))
    await service.queueCapture(webpageCapture(4))
    await service.deliverNow()
    expect((await service.status()).outbox.pending).toBe(4)

    harness.server.captureMode = 'online'
    harness.server.preflightMode = 'online'
    await service.deliverNow()

    expect(harness.server.acceptedCaptures).toMatchObject([
      webpageCapture(1).request,
      { ...viewportImage(storedHash, 2).request, bytes: null },
      viewportImage(newHash, 3).request,
      webpageCapture(4).request,
    ])
    expect((await service.status()).outbox.entryCount).toBe(0)
  })
})
