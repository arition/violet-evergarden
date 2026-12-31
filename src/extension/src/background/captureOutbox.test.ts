import { IDBFactory } from 'fake-indexeddb'
import { describe, expect, it } from 'vitest'
import { imageCapture, webpageCapture } from '@/test/captureFixtures'
import { CaptureOutbox, defaultOutboxLimits } from './captureOutbox'
import type { OutboxBinding } from './captureOutbox'

const binding: OutboxBinding = {
  serverOrigin: 'https://violet.example.test',
  pairingId: 'pairing-a',
}

/** Reads every deliverable capture in order, removing each as a successful upload would. */
async function drainBodies(outbox: CaptureOutbox, target: OutboxBinding = binding) {
  const bodies: unknown[] = []
  for (
    let next = await outbox.nextDelivery(target);
    next;
    next = await outbox.nextDelivery(target)
  ) {
    bodies.push({ kind: next.kind, request: JSON.parse(next.body) })
    await outbox.remove(next.seq)
  }
  return bodies
}

describe('CaptureOutbox', () => {
  it('keeps queued captures in order after the database is closed and reopened', async () => {
    const factory = new IDBFactory()
    const first = await CaptureOutbox.open(factory)
    await first.enqueue(binding, webpageCapture(1))
    await first.enqueue(binding, imageCapture(2))
    await first.enqueue(binding, webpageCapture(3))
    first.close()

    const reopened = await CaptureOutbox.open(factory)

    expect((await reopened.summarize(binding)).pending).toBe(3)
    expect(await drainBodies(reopened)).toMatchObject([
      webpageCapture(1),
      imageCapture(2),
      webpageCapture(3),
    ])
    expect((await reopened.summarize(binding)).entryCount).toBe(0)
  })

  it('refuses a new capture once the entry limit is reached and keeps older ones', async () => {
    const outbox = await CaptureOutbox.open(new IDBFactory(), {
      ...defaultOutboxLimits,
      maxEntries: 2,
    })
    await outbox.enqueue(binding, webpageCapture(1))
    await outbox.enqueue(binding, webpageCapture(2))

    expect(await outbox.enqueue(binding, webpageCapture(3))).toEqual({ ok: false, reason: 'full' })
    expect(await drainBodies(outbox)).toMatchObject([webpageCapture(1), webpageCapture(2)])
  })

  it('refuses captures beyond the total byte budget or the per-capture size limit', async () => {
    const sample = await CaptureOutbox.open(new IDBFactory())
    await sample.enqueue(binding, webpageCapture(1))
    const size = new TextEncoder().encode((await sample.nextDelivery(binding))!.body).byteLength
    sample.close()
    const outbox = await CaptureOutbox.open(new IDBFactory(), {
      maxEntries: 10,
      maxEntryBytes: size,
      maxTotalBytes: size * 2,
    })

    expect((await outbox.enqueue(binding, webpageCapture(1))).ok).toBe(true)
    expect((await outbox.enqueue(binding, webpageCapture(2))).ok).toBe(true)
    expect(await outbox.enqueue(binding, webpageCapture(3))).toEqual({ ok: false, reason: 'full' })
    expect(await outbox.enqueue(binding, webpageCapture(1000))).toEqual({
      ok: false,
      reason: 'too-large',
    })
    expect((await outbox.summarize(binding)).usedBytes).toBe(size * 2)
  })

  it('only delivers captures bound to the current server origin and pairing', async () => {
    const outbox = await CaptureOutbox.open(new IDBFactory())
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
    const outbox = await CaptureOutbox.open(new IDBFactory())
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
    const outbox = await CaptureOutbox.open(new IDBFactory())
    const refused = await outbox.enqueue(binding, webpageCapture(1))
    await outbox.enqueue(binding, webpageCapture(2))
    if (!refused.ok) {
      throw new Error('Expected the capture to be queued.')
    }

    await outbox.quarantine(refused.seq, 'invalid')

    expect(JSON.parse((await outbox.nextDelivery(binding))!.body)).toMatchObject(
      webpageCapture(2).request,
    )
    expect((await outbox.summarize(binding)).quarantined).toEqual([{ reason: 'invalid', count: 1 }])
    expect(await outbox.discardQuarantined(binding)).toBe(1)
    expect((await outbox.summarize(binding)).entryCount).toBe(1)
  })

  it('discards held captures for one origin without touching the current pairing', async () => {
    const outbox = await CaptureOutbox.open(new IDBFactory())
    await outbox.enqueue({ ...binding, pairingId: 'pairing-old' }, webpageCapture(1))
    await outbox.enqueue(binding, webpageCapture(2))

    expect(await outbox.discardHeld(binding.serverOrigin, binding)).toBe(1)
    expect(await drainBodies(outbox)).toMatchObject([webpageCapture(2)])
  })
})
