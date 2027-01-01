import { IDBFactory } from 'fake-indexeddb'
import { afterEach, describe, expect, it } from 'vitest'
import type {
  ImageCaptureRequest,
  QueuedCapture,
  WebpageCaptureRequest,
} from '@/lib/captureContract'
import type { OutboxLimits } from '@/lib/extensionStatus'
import { imageCapture, webpageCapture } from '@/test/captureFixtures'
import {
  CaptureOutbox,
  defaultOutboxLimits,
  describeCapture,
  type OutboxBinding,
} from './captureOutbox'
import { runReadWrite, settleRequest } from './indexedDb'

const binding: OutboxBinding = {
  serverOrigin: 'https://violet.example.test',
  pairingId: 'pairing-a',
}

const textEncoder = new TextEncoder()
const openedOutboxes: CaptureOutbox[] = []

afterEach(() => {
  for (const outbox of openedOutboxes.splice(0)) {
    outbox.close()
  }
})

/** Returns the UTF-8 byte length of a string. */
function utf8ByteLength(text: string): number {
  return textEncoder.encode(text).byteLength
}

/** Opens an outbox backed by in-memory IndexedDB and closes it after the test finishes. */
async function openOutbox(
  options: { factory?: IDBFactory; limits?: OutboxLimits } = {},
): Promise<CaptureOutbox> {
  const outbox = await CaptureOutbox.open(options.factory ?? new IDBFactory(), options.limits)
  openedOutboxes.push(outbox)
  return outbox
}

/** Enqueues a capture and throws if the outbox refuses it. */
async function enqueueAccepted(
  outbox: CaptureOutbox,
  capture: QueuedCapture,
  target: OutboxBinding = binding,
) {
  const result = await outbox.enqueue(target, capture)
  if (!result.ok) {
    throw new Error(`Expected capture to be queued, got ${result.reason}.`)
  }
  return result
}

/** Reads every deliverable capture in order, removing each as an accepted upload would. */
async function drainBodies(outbox: CaptureOutbox, target: OutboxBinding = binding) {
  const bodies: unknown[] = []
  for (
    let next = await outbox.nextDelivery(target);
    next !== null;
    next = await outbox.nextDelivery(target)
  ) {
    bodies.push({ kind: next.kind, request: JSON.parse(next.body) })
    await outbox.remove(next.seq)
  }
  return bodies
}

/** Builds a webpage capture fixture with optional request overrides. */
function buildWebpageCapture(
  index: number,
  overrides: Partial<WebpageCaptureRequest> = {},
): QueuedCapture {
  const capture = webpageCapture(index)
  if (capture.kind !== 'webpage') {
    throw new Error('Expected webpage capture fixture.')
  }
  return {
    kind: 'webpage',
    request: { ...capture.request, ...overrides },
  }
}

/** Builds an image capture fixture with optional request overrides. */
function buildImageCapture(
  index: number,
  overrides: Partial<ImageCaptureRequest> = {},
): QueuedCapture {
  const capture = imageCapture(index)
  if (capture.kind !== 'image') {
    throw new Error('Expected image capture fixture.')
  }
  return {
    kind: 'image',
    request: { ...capture.request, ...overrides },
  }
}

/**
 * Writes an entry without `tier`, `activityId`, `host`, or `title` metadata, matching the format
 * persisted by earlier outbox versions.
 */
async function writeLegacyRow(
  factory: IDBFactory,
  target: OutboxBinding,
  capture: QueuedCapture,
  rawBody?: string,
) {
  const initialOutbox = await CaptureOutbox.open(factory)
  initialOutbox.close()

  const body = rawBody ?? JSON.stringify({ ...capture.request, captureId: crypto.randomUUID() })
  const database = await settleRequest(factory.open('violet-outbox', 1))
  try {
    await runReadWrite(database, ['entries', 'bodies'], async (transaction) => {
      const seq = await settleRequest(
        transaction.objectStore('entries').add({
          serverOrigin: target.serverOrigin,
          pairingId: target.pairingId,
          kind: capture.kind,
          byteSize: utf8ByteLength(body),
          quarantine: null,
        }),
      )
      transaction.objectStore('bodies').add(body, seq)
    })
  } finally {
    database.close()
  }
}

describe('CaptureOutbox', () => {
  it('keeps queued captures in order after the database is closed and reopened', async () => {
    const factory = new IDBFactory()
    const first = await openOutbox({ factory })
    await first.enqueue(binding, webpageCapture(1))
    await first.enqueue(binding, imageCapture(2))
    await first.enqueue(binding, webpageCapture(3))
    first.close()

    const reopened = await openOutbox({ factory })

    expect((await reopened.summarize(binding)).pending).toBe(3)
    expect(await drainBodies(reopened)).toMatchObject([
      webpageCapture(1),
      imageCapture(2),
      webpageCapture(3),
    ])
    expect((await reopened.summarize(binding)).entryCount).toBe(0)
  })

  it('refuses a new capture once the entry limit is reached and keeps older ones', async () => {
    const outbox = await openOutbox({
      limits: { ...defaultOutboxLimits, maxEntries: 2 },
    })
    await outbox.enqueue(binding, webpageCapture(1))
    await outbox.enqueue(binding, webpageCapture(2))

    const refused = await outbox.enqueue(binding, webpageCapture(3))
    expect(refused).toMatchObject({
      ok: false,
      reason: 'full',
    })
    expect(refused.byteSize).toBeGreaterThan(0)
    expect(await drainBodies(outbox)).toMatchObject([webpageCapture(1), webpageCapture(2)])
  })

  it('refuses captures beyond the total byte budget or the per-capture size limit', async () => {
    const sample = await openOutbox()
    await sample.enqueue(binding, webpageCapture(1))
    const entryBytes = utf8ByteLength((await sample.nextDelivery(binding))!.body)
    sample.close()
    const outbox = await openOutbox({
      limits: {
        maxEntries: 10,
        maxEntryBytes: entryBytes,
        maxTotalBytes: entryBytes * 2,
      },
    })

    expect((await outbox.enqueue(binding, webpageCapture(1))).ok).toBe(true)
    expect((await outbox.enqueue(binding, webpageCapture(2))).ok).toBe(true)
    expect(await outbox.enqueue(binding, webpageCapture(3))).toMatchObject({
      ok: false,
      reason: 'full',
    })
    expect(await outbox.enqueue(binding, webpageCapture(1000))).toMatchObject({
      ok: false,
      reason: 'too-large',
    })
    expect((await outbox.summarize(binding)).usedBytes).toBe(entryBytes * 2)
  })

  it('only delivers captures bound to the current server origin and pairing', async () => {
    const outbox = await openOutbox()
    const otherServer = { serverOrigin: 'https://other.example.test', pairingId: 'pairing-a' }
    const otherPairing = { ...binding, pairingId: 'pairing-b' }
    await outbox.enqueue(otherServer, webpageCapture(1))
    await outbox.enqueue(otherPairing, webpageCapture(2))
    await outbox.enqueue(binding, webpageCapture(3))

    expect(await drainBodies(outbox)).toMatchObject([webpageCapture(3)])
    expect((await outbox.summarize(binding)).held).toEqual([
      { serverOrigin: 'https://other.example.test', count: 1 },
      { serverOrigin: 'https://violet.example.test', count: 1 },
    ])
  })

  it('moves held captures to a new pairing only for the same server origin', async () => {
    const outbox = await openOutbox()
    const oldPairing = { ...binding, pairingId: 'pairing-old' }
    await outbox.enqueue(oldPairing, webpageCapture(1))
    await outbox.enqueue(
      { serverOrigin: 'https://other.example.test', pairingId: 'x' },
      webpageCapture(2),
    )
    await outbox.enqueue(oldPairing, webpageCapture(3))

    expect(await outbox.adoptHeld(binding)).toBe(2)
    expect(await drainBodies(outbox)).toMatchObject([webpageCapture(1), webpageCapture(3)])
    expect((await outbox.summarize(binding)).held).toEqual([
      { serverOrigin: 'https://other.example.test', count: 1 },
    ])
  })

  it('skips quarantined captures until the owner discards them', async () => {
    const outbox = await openOutbox()
    const invalid = await enqueueAccepted(outbox, webpageCapture(1))
    await enqueueAccepted(outbox, webpageCapture(2))

    await outbox.quarantine(invalid.seq, 'invalid')

    expect(JSON.parse((await outbox.nextDelivery(binding))!.body)).toMatchObject(
      webpageCapture(2).request,
    )
    expect((await outbox.summarize(binding)).quarantined).toEqual([{ reason: 'invalid', count: 1 }])
    expect(await outbox.discardQuarantined(binding)).toBe(1)
    expect((await outbox.summarize(binding)).entryCount).toBe(1)
  })

  it('discards held captures for one origin without touching the current pairing', async () => {
    const outbox = await openOutbox()
    await outbox.enqueue({ ...binding, pairingId: 'pairing-old' }, webpageCapture(1))
    await outbox.enqueue(binding, webpageCapture(2))

    expect(await outbox.discardHeld(binding.serverOrigin, binding)).toBe(1)
    expect(await drainBodies(outbox)).toMatchObject([webpageCapture(2)])
  })

  it('counts pending captures by tier, leaving out quarantined and held ones', async () => {
    const outbox = await openOutbox()
    const oldPairing = { ...binding, pairingId: 'pairing-old' }
    const conflicting = await enqueueAccepted(outbox, buildWebpageCapture(1, { tier: 'Vault' }))
    await enqueueAccepted(outbox, webpageCapture(2))
    await enqueueAccepted(outbox, imageCapture(3))
    await enqueueAccepted(outbox, webpageCapture(4))
    await enqueueAccepted(outbox, imageCapture(5), oldPairing)
    await enqueueAccepted(outbox, webpageCapture(6), oldPairing)
    await outbox.quarantine(conflicting.seq, 'conflict')

    expect(await outbox.summarize(binding)).toMatchObject({
      pending: 3,
      pendingByTier: { stream: 2, vault: 1 },
    })

    expect(await outbox.adoptHeld(binding)).toBe(2)
    expect(await outbox.retryConflicts(binding)).toBe(1)

    expect(await outbox.summarize(binding)).toMatchObject({
      pending: 6,
      pendingByTier: { stream: 3, vault: 3 },
    })
    expect((await outbox.summarize(null)).pendingByTier).toEqual({ stream: 0, vault: 0 })
  })

  it('delivers new captures with their tier, activity ID, host, title, and size', async () => {
    const outbox = await openOutbox()
    const webpage = await enqueueAccepted(
      outbox,
      buildWebpageCapture(1, { canonicalUrl: 'https://www.example.com/canonical#top' }),
    )
    const image = await enqueueAccepted(outbox, imageCapture(2))

    const first = await outbox.nextDelivery(binding)
    expect(first).toMatchObject({
      seq: webpage.seq,
      kind: 'webpage',
      tier: 'Stream',
      activityId: webpage.activityId,
      host: 'www.example.com',
      title: 'Synthetic article 1',
      byteSize: webpage.byteSize,
    })
    expect(utf8ByteLength(first!.body)).toBe(webpage.byteSize)
    await outbox.remove(webpage.seq)

    expect(await outbox.nextDelivery(binding)).toMatchObject({
      seq: image.seq,
      kind: 'image',
      tier: 'Vault',
      activityId: image.activityId,
      host: 'example.com',
      title: 'Synthetic image 2',
      byteSize: image.byteSize,
    })
    expect(webpage.activityId).not.toBe(image.activityId)
  })

  it('reports the size of captures exceeding the per-entry limit', async () => {
    const outbox = await openOutbox({
      limits: { ...defaultOutboxLimits, maxEntryBytes: 10 },
    })
    const refused = await outbox.enqueue(binding, webpageCapture(1))

    expect(refused).toMatchObject({ ok: false, reason: 'too-large' })
    expect(refused.byteSize).toBeGreaterThan(10)
  })

  it('summarizes and delivers rows queued before tier metadata was stored', async () => {
    const factory = new IDBFactory()
    await writeLegacyRow(factory, binding, webpageCapture(1))
    await writeLegacyRow(factory, binding, imageCapture(2))
    await writeLegacyRow(factory, binding, webpageCapture(3), '{malformed')
    const outbox = await openOutbox({ factory })
    await enqueueAccepted(outbox, imageCapture(4))

    expect(await outbox.summarize(binding)).toMatchObject({
      pending: 4,
      pendingByTier: { stream: 3, vault: 1 },
    })

    const first = await outbox.nextDelivery(binding)
    expect(first).toMatchObject({
      kind: 'webpage',
      tier: 'Stream',
      activityId: null,
      host: 'example.com',
      title: 'Synthetic article 1',
    })
    expect(JSON.parse(first!.body)).toMatchObject(webpageCapture(1).request)
    await outbox.remove(first!.seq)

    const second = await outbox.nextDelivery(binding)
    expect(second).toMatchObject({
      kind: 'image',
      tier: 'Vault',
      activityId: null,
      host: 'example.com',
      title: 'Synthetic image 2',
    })
    await outbox.remove(second!.seq)

    const malformed = await outbox.nextDelivery(binding)
    expect(malformed).toMatchObject({
      kind: 'webpage',
      tier: 'Stream',
      activityId: null,
      host: null,
      title: null,
      body: '{malformed',
    })
  })
})

describe('describeCapture', () => {
  it('prefers canonical URLs for webpages and source page URLs for images', () => {
    expect(
      describeCapture(
        buildWebpageCapture(1, {
          url: 'https://fallback.example.test/path?token=secret',
          canonicalUrl: 'https://canonical.example.test/articles/1?token=secret#top',
          title: '  Article\n\ttitle  ',
        }),
      ),
    ).toEqual({
      tier: 'Stream',
      kind: 'webpage',
      host: 'canonical.example.test',
      title: 'Article title',
    })

    expect(
      describeCapture(
        buildImageCapture(1, {
          sourcePageUrl: null,
          url: 'https://cdn.example.test/photo.png?sig=abc',
          title: '   ',
        }),
      ),
    ).toEqual({
      tier: 'Vault',
      kind: 'image',
      host: 'cdn.example.test',
      title: null,
    })
  })
})
