import { IDBFactory } from 'fake-indexeddb'
import { afterEach, describe, expect, it } from 'vitest'
import type { CaptureKind, CaptureTier } from '@/lib/captureContract'
import { emptyCaptureCounters, maxRecentActivity } from '@/lib/extensionStatus'
import {
  activityHost,
  activityTitle,
  ExtensionMetricsStore,
  maxActivityTitleChars,
  type ActivityCapture,
  type DeliveredActivity,
} from './extensionMetrics'

const openedStores: ExtensionMetricsStore[] = []

afterEach(() => {
  for (const store of openedStores.splice(0)) {
    store.close()
  }
})

/** Returns a local epoch timestamp using 1-based calendar month numbers. */
function localTimestamp(
  year: number,
  month: number,
  day: number,
  hour = 0,
  minute = 0,
  second = 0,
): number {
  return new Date(year, month - 1, day, hour, minute, second).getTime()
}

/** Creates a controllable clock so tests can step across timestamps and local midnight. */
function createClock(initialTimeMs = localTimestamp(2025, 3, 14, 9, 0)) {
  let currentTimeMs = initialTimeMs
  return {
    now: () => currentTimeMs,
    set(timestampMs: number) {
      currentTimeMs = timestampMs
    },
    advance(deltaMs: number) {
      currentTimeMs += deltaMs
    },
  }
}

/** Opens a metrics store backed by an isolated in-memory IndexedDB and controllable clock. */
async function openStore(initialTimeMs?: number) {
  const factory = new IDBFactory()
  const clock = createClock(initialTimeMs)
  const open = async () => {
    const instance = await ExtensionMetricsStore.open(factory, clock.now)
    openedStores.push(instance)
    return instance
  }
  let activeStore = await open()
  return {
    clock,
    store: activeStore,
    async reopen() {
      activeStore.close()
      activeStore = await open()
      return activeStore
    },
  }
}

/** Builds redacted capture metadata with default Stream webpage values. */
function buildCapture(overrides: Partial<ActivityCapture> = {}): ActivityCapture {
  return {
    tier: 'Stream',
    kind: 'webpage',
    host: 'example.test',
    title: 'Example page',
    byteSize: 100,
    ...overrides,
  }
}

/** Builds a delivered capture payload with default wire bytes and zero deduplication savings. */
function buildDelivered(
  activityId: string | null,
  overrides: Partial<DeliveredActivity> = {},
): DeliveredActivity {
  return {
    ...buildCapture(),
    activityId,
    bytesSent: 100,
    savedBytes: 0,
    ...overrides,
  }
}

describe('ExtensionMetricsStore counters', () => {
  it('starts empty with the all-time window and day set at creation', async () => {
    const { clock, store } = await openStore()

    expect(await store.snapshot()).toEqual({
      day: '2025-03-14',
      today: emptyCaptureCounters(),
      allTime: emptyCaptureCounters(),
      startedAt: clock.now(),
      lastCapturedAt: null,
      lastDeliveredAt: null,
      recent: [],
    })
  })

  it('counts queued and delivered captures for each tier and kind', async () => {
    const { store } = await openStore()
    const captureBuckets: ReadonlyArray<{ tier: CaptureTier; kind: CaptureKind }> = [
      { tier: 'Stream', kind: 'webpage' },
      { tier: 'Stream', kind: 'image' },
      { tier: 'Vault', kind: 'webpage' },
      { tier: 'Vault', kind: 'image' },
    ]

    for (const [index, bucket] of captureBuckets.entries()) {
      // Give each bucket a distinct count so swapped tier or kind keys fail the assertion.
      const capture = buildCapture(bucket)
      for (let repeat = 0; repeat <= index; repeat += 1) {
        const activityId = await store.recordQueued(capture)
        await store.recordDelivered(buildDelivered(activityId, { ...capture, bytesSent: 10 }))
      }
    }

    const metrics = await store.snapshot()
    const expectedCounts = {
      stream: { webpage: 1, image: 2 },
      vault: { webpage: 3, image: 4 },
    }
    for (const counters of [metrics.today, metrics.allTime]) {
      expect(counters.queued).toEqual(expectedCounts)
      expect(counters.delivered).toEqual(expectedCounts)
      expect(counters.bytesUploaded).toBe(100)
      expect(counters.dedupHits).toBe(0)
      expect(counters.bytesSaved).toBe(0)
    }
  })

  it('stamps the last capture and last delivery times separately', async () => {
    const { clock, store } = await openStore()

    const queuedAt = clock.now()
    const activityId = await store.recordQueued(buildCapture())
    clock.advance(5_000)
    expect((await store.snapshot()).lastDeliveredAt).toBeNull()

    const deliveredAt = clock.now()
    await store.recordDelivered(buildDelivered(activityId, { bytesSent: 50 }))

    const metrics = await store.snapshot()
    expect(metrics.lastCapturedAt).toBe(queuedAt)
    expect(metrics.lastDeliveredAt).toBe(deliveredAt)
  })

  it('counts preflight hits as deduplicated and tracks uploaded and saved bytes', async () => {
    const { store } = await openStore()
    const webpage = buildCapture({ kind: 'webpage', byteSize: 1_200 })
    const image = buildCapture({ kind: 'image', byteSize: 4_000 })

    const webpageId = await store.recordQueued(webpage)
    await store.recordDelivered(
      buildDelivered(webpageId, { ...webpage, bytesSent: 1_200, savedBytes: 0 }),
    )
    const imageId = await store.recordQueued(image)
    await store.recordDelivered(
      buildDelivered(imageId, { ...image, bytesSent: 300, savedBytes: 3_700 }),
    )

    const metrics = await store.snapshot()
    for (const counters of [metrics.today, metrics.allTime]) {
      expect(counters.delivered.stream).toEqual({ webpage: 1, image: 1 })
      expect(counters.dedupHits).toBe(1)
      expect(counters.bytesUploaded).toBe(1_500)
      expect(counters.bytesSaved).toBe(3_700)
    }
    expect(metrics.recent).toHaveLength(2)
    expect(metrics.recent[0]).toMatchObject({
      id: imageId,
      outcome: 'deduped',
      savedBytes: 3_700,
      reason: null,
    })
    expect(metrics.recent[1]).toMatchObject({
      id: webpageId,
      outcome: 'delivered',
      savedBytes: 0,
      reason: null,
    })
  })

  it('counts local drops, delivery retries, and server refusals', async () => {
    const { store } = await openStore()
    const refusedPage = buildCapture({ title: 'Refused' })

    await store.recordDropped({ ...buildCapture({ title: 'Full' }), reason: 'outbox-full' })
    await store.recordDropped({ ...buildCapture({ title: 'Huge' }), reason: 'too-large' })
    await store.recordRetry()
    await store.recordRetry()
    await store.recordRetry()
    const activityId = await store.recordQueued(refusedPage)
    await store.recordQuarantined({
      ...refusedPage,
      activityId,
      reason: 'unsupported',
    })

    const metrics = await store.snapshot()
    for (const counters of [metrics.today, metrics.allTime]) {
      expect(counters.dropped).toBe(2)
      expect(counters.retries).toBe(3)
      expect(counters.quarantined).toBe(1)
      expect(counters.delivered).toEqual(emptyCaptureCounters().delivered)
    }
    expect(metrics.lastDeliveredAt).toBeNull()
    expect(
      metrics.recent.map(({ title, outcome, reason }) => ({ title, outcome, reason })),
    ).toEqual([
      { title: 'Refused', outcome: 'quarantined', reason: 'unsupported' },
      { title: 'Huge', outcome: 'dropped', reason: 'too-large' },
      { title: 'Full', outcome: 'dropped', reason: 'outbox-full' },
    ])
    // Dropped captures never reach the outbox, so queued counts include only the refused capture.
    expect(metrics.today.queued.stream.webpage).toBe(1)
  })

  it('does not lose counts when several captures are recorded concurrently', async () => {
    const { store } = await openStore()

    await Promise.all(Array.from({ length: 12 }, () => store.recordQueued(buildCapture())))

    const metrics = await store.snapshot()
    expect(metrics.today.queued.stream.webpage).toBe(12)
    expect(metrics.allTime.queued.stream.webpage).toBe(12)
    expect(new Set(metrics.recent.map((entry) => entry.id)).size).toBe(12)
  })
})

describe('ExtensionMetricsStore day rollover', () => {
  it('zeroes today at local midnight on read and keeps all-time totals', async () => {
    const { clock, store } = await openStore()
    const startedAt = clock.now()
    clock.set(localTimestamp(2025, 3, 14, 23, 59, 30))
    await store.recordQueued(buildCapture())
    await store.recordRetry()

    clock.set(localTimestamp(2025, 3, 15, 0, 0, 1))
    const metrics = await store.snapshot()

    expect(metrics.day).toBe('2025-03-15')
    expect(metrics.today).toEqual(emptyCaptureCounters())
    expect(metrics.allTime.queued.stream.webpage).toBe(1)
    expect(metrics.allTime.retries).toBe(1)
    expect(metrics.startedAt).toBe(startedAt)
  })

  it('starts the new day from zero when the first write after midnight arrives', async () => {
    const { clock, store } = await openStore()
    const startedAt = clock.now()
    const vaultPage = buildCapture({ tier: 'Vault' })
    await store.recordQueued(vaultPage)
    await store.recordQueued(vaultPage)

    clock.set(localTimestamp(2025, 3, 15, 0, 0))
    await store.recordQueued(vaultPage)
    const metrics = await store.snapshot()

    expect(metrics.day).toBe('2025-03-15')
    expect(metrics.today.queued.vault.webpage).toBe(1)
    expect(metrics.allTime.queued.vault.webpage).toBe(3)
    expect(metrics.startedAt).toBe(startedAt)
    // Midnight rollover keeps prior entries in the recent activity log.
    expect(metrics.recent).toHaveLength(3)
  })

  it('keeps today counting through the last second before midnight', async () => {
    const { clock, store } = await openStore()
    await store.recordQueued(buildCapture())

    clock.set(localTimestamp(2025, 3, 14, 23, 59, 59))
    await store.recordQueued(buildCapture())

    const metrics = await store.snapshot()
    expect(metrics.day).toBe('2025-03-14')
    expect(metrics.today.queued.stream.webpage).toBe(2)
  })
})

describe('ExtensionMetricsStore recent activity', () => {
  it('keeps only the newest entries once more captures arrive than the log holds', async () => {
    const { clock, store } = await openStore()
    const overflowCount = 5
    const totalCaptures = maxRecentActivity + overflowCount

    for (let index = 0; index < totalCaptures; index += 1) {
      await store.recordQueued(buildCapture({ title: `Page ${index}` }))
      clock.advance(1_000)
    }

    const { recent } = await store.snapshot()
    expect(maxRecentActivity).toBe(20)
    expect(recent).toHaveLength(maxRecentActivity)
    expect(recent[0]?.title).toBe(`Page ${totalCaptures - 1}`)
    expect(recent.at(-1)?.title).toBe(`Page ${overflowCount}`)
    const createdTimes = recent.map((entry) => entry.createdAt)
    expect(createdTimes).toEqual(createdTimes.toSorted((a, b) => b - a))
  })

  it('updates a queued entry in place when it is delivered', async () => {
    const { clock, store } = await openStore()
    const queuedAt = clock.now()
    const firstPage = buildCapture({ title: 'First', byteSize: 500 })
    const activityId = await store.recordQueued(firstPage)
    clock.advance(1_000)
    await store.recordQueued(buildCapture({ title: 'Second' }))
    clock.advance(1_000)

    const deliveredAt = clock.now()
    await store.recordDelivered(
      buildDelivered(activityId, { ...firstPage, byteSize: 520, bytesSent: 520 }),
    )

    const { recent } = await store.snapshot()
    expect(recent.map((entry) => entry.title)).toEqual(['Second', 'First'])
    expect(recent[1]).toMatchObject({
      id: activityId,
      outcome: 'delivered',
      reason: null,
      savedBytes: 0,
      byteSize: 520,
      createdAt: queuedAt,
      updatedAt: deliveredAt,
    })
  })

  it('updates a queued entry in place when the server refuses it', async () => {
    const { clock, store } = await openStore()
    const queuedAt = clock.now()
    const image = buildCapture({ kind: 'image' })
    const activityId = await store.recordQueued(image)
    clock.advance(2_000)

    await store.recordQuarantined({
      ...image,
      activityId,
      reason: 'too-large',
    })

    const { recent } = await store.snapshot()
    expect(recent).toHaveLength(1)
    expect(recent[0]).toMatchObject({
      id: activityId,
      outcome: 'quarantined',
      reason: 'too-large',
      createdAt: queuedAt,
      updatedAt: queuedAt + 2_000,
    })
  })

  it('adds a fresh entry when the queued one already aged out of the log', async () => {
    const { clock, store } = await openStore()
    const oldPage = buildCapture({ title: 'Old page' })
    const activityId = await store.recordQueued(oldPage)
    for (let index = 0; index < maxRecentActivity; index += 1) {
      await store.recordQueued(buildCapture({ title: `Newer ${index}` }))
    }
    expect((await store.snapshot()).recent.some((entry) => entry.id === activityId)).toBe(false)
    clock.advance(60_000)

    await store.recordDelivered(buildDelivered(activityId, { ...oldPage, savedBytes: 40 }))

    const { recent } = await store.snapshot()
    expect(recent).toHaveLength(maxRecentActivity)
    expect(recent[0]).toMatchObject({
      id: activityId,
      title: 'Old page',
      outcome: 'deduped',
      savedBytes: 40,
      createdAt: clock.now(),
      updatedAt: clock.now(),
    })
    expect(recent.at(-1)?.title).toBe('Newer 1')
  })

  it('adds a fresh entry for a delivery without an activity ID', async () => {
    const { store } = await openStore()
    await store.recordQueued(buildCapture({ title: 'Tracked' }))

    await store.recordDelivered(buildDelivered(null, { title: 'Legacy' }))

    const { recent } = await store.snapshot()
    expect(recent.map(({ title, outcome }) => ({ title, outcome }))).toEqual([
      { title: 'Legacy', outcome: 'delivered' },
      { title: 'Tracked', outcome: 'queued' },
    ])
  })

  it('stores only a redacted host and a cleaned title', async () => {
    const { store } = await openStore()

    await store.recordQueued(
      buildCapture({
        host: activityHost(
          'https://user:pass@news.example.test/private/path?access_token=abc&q=1#frag',
        ),
        title: `  Breaking\n\tnews\0 ${'x'.repeat(200)}`,
      }),
    )

    const [entry] = (await store.snapshot()).recent
    expect(entry?.host).toBe('news.example.test')
    expect(entry?.title?.startsWith('Breaking news ')).toBe(true)
    expect(Array.from(entry?.title ?? '')).toHaveLength(maxActivityTitleChars)
    expect(JSON.stringify(entry)).not.toMatch(/user|pass|private|access_token|abc|frag|\0/)
  })

  it('reuses the activity ID the caller supplies', async () => {
    const { store } = await openStore()

    const activityId = await store.recordQueued({
      ...buildCapture(),
      activityId: 'outbox-entry-7',
    })

    expect(activityId).toBe('outbox-entry-7')
    expect((await store.snapshot()).recent[0]?.id).toBe('outbox-entry-7')
  })
})

describe('ExtensionMetricsStore persistence and reset', () => {
  it('keeps counters, timestamps, and activity after the database is reopened', async () => {
    const { clock, store, reopen } = await openStore()
    const startedAt = clock.now()
    const vaultImage = buildCapture({ tier: 'Vault', kind: 'image' })
    const activityId = await store.recordQueued(vaultImage)
    clock.advance(1_000)
    await store.recordDelivered(
      buildDelivered(activityId, { ...vaultImage, bytesSent: 80, savedBytes: 20 }),
    )
    await store.recordRetry()
    const beforeReopen = await store.snapshot()

    clock.advance(60_000)
    const reopenedStore = await reopen()
    const afterReopen = await reopenedStore.snapshot()

    expect(afterReopen).toEqual(beforeReopen)
    expect(afterReopen.startedAt).toBe(startedAt)
    expect(afterReopen.allTime.delivered.vault.image).toBe(1)
    expect(afterReopen.allTime.bytesSaved).toBe(20)
    expect(afterReopen.lastCapturedAt).toBe(startedAt)
    expect(afterReopen.lastDeliveredAt).toBe(startedAt + 1_000)
    expect(afterReopen.recent[0]).toMatchObject({ id: activityId, outcome: 'deduped' })
  })

  it('clears every counter, timestamp, and activity entry on reset', async () => {
    const { clock, store, reopen } = await openStore()
    const activityId = await store.recordQueued(buildCapture())
    await store.recordDelivered(buildDelivered(activityId, { savedBytes: 10 }))
    await store.recordDropped({ ...buildCapture(), reason: 'too-large' })
    await store.recordRetry()

    const resetAt = localTimestamp(2025, 4, 2, 18, 30)
    clock.set(resetAt)
    const cleared = await store.reset()

    const expectedCleared = {
      day: '2025-04-02',
      today: emptyCaptureCounters(),
      allTime: emptyCaptureCounters(),
      startedAt: resetAt,
      lastCapturedAt: null,
      lastDeliveredAt: null,
      recent: [],
    }
    expect(cleared).toEqual(expectedCleared)
    expect(await store.snapshot()).toEqual(expectedCleared)

    const reopenedStore = await reopen()
    expect(await reopenedStore.snapshot()).toEqual(expectedCleared)
  })

  it('counts again from zero after a reset', async () => {
    const { store } = await openStore()
    await store.recordQueued(buildCapture())
    await store.reset()

    await store.recordQueued(buildCapture({ kind: 'image' }))

    const metrics = await store.snapshot()
    expect(metrics.allTime.queued).toEqual({
      stream: { webpage: 0, image: 1 },
      vault: { webpage: 0, image: 0 },
    })
    expect(metrics.recent).toHaveLength(1)
  })
})

describe('activityHost', () => {
  it.each([
    [
      'https://alice:hunter2@Shop.Example.test:8443/cart/42?token=s3cret&id=9#pay',
      'shop.example.test',
    ],
    ['http://example.test./', 'example.test'],
  ])('extracts canonical host from %s', (url, expectedHost) => {
    expect(activityHost(url)).toBe(expectedHost)
  })

  it.each([
    'file:///home/user/notes.html',
    'chrome://settings',
    'javascript:alert(1)',
    'data:text/html,hello',
  ])('rejects non-HTTP(S) address %s', (url) => {
    expect(activityHost(url)).toBeNull()
  })

  it.each([null, undefined, '', 'not a url'])(
    'returns null for missing or malformed input %o',
    (input) => {
      expect(activityHost(input)).toBeNull()
    },
  )
})

describe('activityTitle', () => {
  it('removes null bytes and collapses whitespace', () => {
    expect(activityTitle('  Hello\0\n\n\tworld   again ')).toBe('Hello world again')
  })

  it.each([null, undefined, '', ' \n\t\0 '])(
    'returns null for missing or blank input %o',
    (input) => {
      expect(activityTitle(input)).toBeNull()
    },
  )

  it('keeps a title at the character limit unchanged', () => {
    const title = 'a'.repeat(maxActivityTitleChars)
    expect(activityTitle(title)).toBe(title)
  })

  it('truncates long titles to 120 code points without splitting surrogate pairs', () => {
    // Leading single-unit character puts a UTF-16 code-unit cut in the middle of an emoji.
    const title = activityTitle(`a${'😀'.repeat(150)}`) ?? ''

    expect(maxActivityTitleChars).toBe(120)
    expect(Array.from(title)).toHaveLength(maxActivityTitleChars)
    expect(title).toBe(`a${'😀'.repeat(maxActivityTitleChars - 1)}`)
    expect(title.isWellFormed()).toBe(true)
  })

  it('trims trailing whitespace left after truncation', () => {
    const title = activityTitle(`${'a'.repeat(maxActivityTitleChars - 1)} tail`)

    expect(title).toBe('a'.repeat(maxActivityTitleChars - 1))
  })
})
