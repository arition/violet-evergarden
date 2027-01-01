import { describe, expect, it } from 'vitest'
import { emptyCaptureCounters, emptyExtensionMetrics, localDayKey } from './extensionStatus'

const zeroedCounters = {
  queued: { stream: { webpage: 0, image: 0 }, vault: { webpage: 0, image: 0 } },
  delivered: { stream: { webpage: 0, image: 0 }, vault: { webpage: 0, image: 0 } },
  dedupHits: 0,
  bytesUploaded: 0,
  bytesSaved: 0,
  retries: 0,
  quarantined: 0,
  dropped: 0,
}

describe('emptyCaptureCounters', () => {
  it('starts every counter at zero', () => {
    expect(emptyCaptureCounters()).toEqual(zeroedCounters)
  })

  it('returns independent counters within and across calls', () => {
    const first = emptyCaptureCounters()
    first.queued.stream.webpage += 1
    first.retries += 1
    expect(first.queued.vault.webpage).toBe(0)
    expect(first.delivered.stream.webpage).toBe(0)
    expect(emptyCaptureCounters()).toEqual(zeroedCounters)
  })
})

describe('emptyExtensionMetrics', () => {
  it('starts both windows at zero with no activity or timestamps', () => {
    const now = new Date(2025, 2, 7, 15, 30).getTime()
    expect(emptyExtensionMetrics(now)).toEqual({
      day: '2025-03-07',
      today: zeroedCounters,
      allTime: zeroedCounters,
      startedAt: now,
      lastCapturedAt: null,
      lastDeliveredAt: null,
      recent: [],
    })
  })

  it('keeps today and all-time counters separate', () => {
    const metrics = emptyExtensionMetrics(0)
    metrics.today.dropped += 1
    expect(metrics.allTime.dropped).toBe(0)
  })
})

describe('localDayKey', () => {
  it('uses the local calendar day on each side of midnight', () => {
    expect(localDayKey(new Date(2024, 11, 31, 23, 59).getTime())).toBe('2024-12-31')
    expect(localDayKey(new Date(2025, 0, 1, 0, 0).getTime())).toBe('2025-01-01')
  })
})
