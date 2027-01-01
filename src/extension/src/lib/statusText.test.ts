import { describe, expect, it } from 'vitest'
import { emptyExtensionMetrics, quarantineReasons } from './extensionStatus'
import type {
  ExtensionStatus,
  OutboxSummary,
  PassiveTabOffReason,
  RecentActivityItem,
} from './extensionStatus'
import {
  describeActivityOutcome,
  describePassiveOffReason,
  describeQuarantine,
  describeSyncHealth,
  formatBytes,
  formatDateTime,
  formatRelativeTime,
  formatShortTimestamp,
  formatTime,
  syncHealthOf,
} from './statusText'
import type { SyncHealth } from './statusText'

const now = new Date(2025, 5, 15, 14, 30).getTime()
const minuteMs = 60 * 1000
const hourMs = 60 * minuteMs

/** Default empty outbox summary with optional field overrides. */
function outboxWith(overrides: Partial<OutboxSummary> = {}): OutboxSummary {
  return {
    pending: 0,
    pendingByTier: { stream: 0, vault: 0 },
    quarantined: [],
    held: [],
    entryCount: 0,
    usedBytes: 0,
    limits: { maxEntries: 100, maxEntryBytes: 1024, maxTotalBytes: 10_240 },
    ...overrides,
  }
}

/** A paired, healthy, idle status; `overrides` replaces whole top-level fields. */
function statusWith(overrides: Partial<ExtensionStatus> = {}): ExtensionStatus {
  return {
    connection: {
      serverOrigin: 'https://violet.example.test',
      deviceName: 'Laptop',
      connectedAt: now - hourMs,
    },
    issue: null,
    pairing: null,
    outbox: outboxWith(),
    delivery: null,
    passiveCapture: { paused: false, rules: [] },
    websiteAccess: true,
    syncing: false,
    metrics: emptyExtensionMetrics(now),
    ...overrides,
  }
}

const unpaired = { connection: null } satisfies Partial<ExtensionStatus>

describe('describePassiveOffReason', () => {
  const reasonPatterns: Record<PassiveTabOffReason, RegExp> = {
    'not-paired': /connect/i,
    'website-access-missing': /access/i,
    'private-tab': /private/i,
    'unsupported-url': /http/i,
    paused: /paused/i,
    'local-network': /local network/i,
    'violet-server': /violet/i,
    'sign-in': /sign-in/i,
    webmail: /webmail/i,
    banking: /bank/i,
    'blocked-domain': /block/i,
    'settings-unavailable': /settings/i,
  }
  const entries = Object.entries(reasonPatterns) as Array<[PassiveTabOffReason, RegExp]>

  it('gives every reason its own sentence', () => {
    const texts = entries.map(([reason]) => describePassiveOffReason(reason))

    for (const text of texts) {
      expect(text).toMatch(/^[A-Z].*\.$/)
    }
    expect(new Set(texts).size).toBe(entries.length)
  })

  it.each(entries)('names what caused %s', (reason, pattern) => {
    expect(describePassiveOffReason(reason)).toMatch(pattern)
  })
})

describe('syncHealthOf', () => {
  it.each<[string, Partial<ExtensionStatus>, SyncHealth]>([
    ['a fresh install', unpaired, 'not-connected'],
    [
      'a pending pairing, even after an earlier rejected token',
      {
        ...unpaired,
        issue: {
          kind: 'credentials-rejected',
          serverOrigin: 'https://violet.example.test',
          at: now - minuteMs,
        },
        pairing: {
          serverOrigin: 'https://violet.example.test',
          deviceName: 'Laptop',
          approvalCode: 'ABCD-1234',
          expiresAt: now + 10 * minuteMs,
        },
      },
      'awaiting-approval',
    ],
    [
      'a rejected Device Token',
      {
        ...unpaired,
        issue: {
          kind: 'credentials-rejected',
          serverOrigin: 'https://violet.example.test',
          at: now,
        },
      },
      'token-rejected',
    ],
    ['an idle, empty outbox', {}, 'synced'],
    [
      'zero-count quarantine groups',
      { outbox: outboxWith({ quarantined: [{ reason: 'invalid', count: 0 }] }) },
      'synced',
    ],
    [
      'a send in flight, even while retrying a prior failure',
      {
        syncing: true,
        delivery: { problem: 'busy', failures: 1, nextAttemptAt: now + minuteMs },
      },
      'syncing',
    ],
    ['pending captures waiting to send', { outbox: outboxWith({ pending: 3 }) }, 'syncing'],
    [
      'an unreachable server with a retry scheduled',
      { delivery: { problem: 'unreachable', failures: 2, nextAttemptAt: now + minuteMs } },
      'offline',
    ],
    [
      'a busy server with a retry scheduled',
      { delivery: { problem: 'busy', failures: 1, nextAttemptAt: now + minuteMs } },
      'retrying',
    ],
    [
      'delivery that stopped until the owner acts',
      { delivery: { problem: 'permission-missing', failures: 1, nextAttemptAt: null } },
      'attention',
    ],
    [
      'captures refused by the server',
      { outbox: outboxWith({ quarantined: [{ reason: 'invalid', count: 1 }] }) },
      'attention',
    ],
    ['an outbox full by entry count', { outbox: outboxWith({ entryCount: 100 }) }, 'attention'],
    ['an outbox full by byte size', { outbox: outboxWith({ usedBytes: 10_240 }) }, 'attention'],
  ])('reports %s', (_name, overrides, expected) => {
    expect(syncHealthOf(statusWith(overrides))).toBe(expected)
  })
})

describe('describeSyncHealth', () => {
  const expectedLabels: Record<SyncHealth, string> = {
    synced: 'Synced',
    syncing: 'Syncing',
    retrying: 'Retrying',
    offline: 'Offline',
    attention: 'Attention',
    'awaiting-approval': 'Waiting for approval',
    'token-rejected': 'Token rejected',
    'not-connected': 'Not connected',
  }

  it.each(Object.entries(expectedLabels) as Array<[SyncHealth, string]>)(
    'labels %s as %j',
    (health, label) => {
      expect(describeSyncHealth(health)).toBe(label)
    },
  )
})

describe('describeActivityOutcome', () => {
  type Outcome = Pick<RecentActivityItem, 'outcome' | 'reason'>

  it.each<[Outcome, RegExp]>([
    [{ outcome: 'queued', reason: null }, /waiting/i],
    [{ outcome: 'delivered', reason: null }, /^sent$/i],
    [{ outcome: 'deduped', reason: null }, /already on the server/i],
    [{ outcome: 'dropped', reason: 'outbox-full' }, /outbox was full/i],
    [{ outcome: 'dropped', reason: 'too-large' }, /too large/i],
    [{ outcome: 'dropped', reason: null }, /not saved/i],
    [{ outcome: 'quarantined', reason: null }, /refused/i],
  ])('describes %j', (item, pattern) => {
    expect(describeActivityOutcome(item)).toMatch(pattern)
  })

  it.each(quarantineReasons)('gives the server reason %s for a refused capture', (reason) => {
    expect(describeActivityOutcome({ outcome: 'quarantined', reason })).toBe(
      describeQuarantine(reason),
    )
  })
})

describe('formatBytes', () => {
  it.each([
    [0, '0 B'],
    [512, '512 B'],
    [1023, '1,023 B'],
    [1024, '1 KB'],
    [1536, '1.5 KB'],
    [900 * 1024, '900 KB'],
    [1024 * 1024, '1 MB'],
    [2.34 * 1024 * 1024, '2.3 MB'],
    [50 * 1024 * 1024, '50 MB'],
  ])('formats %d bytes as %j', (bytes, expected) => {
    expect(formatBytes(bytes)).toBe(expected)
  })
})

describe('formatRelativeTime', () => {
  it.each([
    [0, 'just now'],
    [59 * 1000, 'just now'],
    [-30 * 1000, 'just now'],
    [minuteMs, '1m ago'],
    [42 * minuteMs + 30 * 1000, '42m ago'],
    [hourMs, '1h ago'],
    [23 * hourMs + 59 * minuteMs, '23h ago'],
  ])('formats a timestamp %d ms old as %j', (ageMs, expected) => {
    expect(formatRelativeTime(now - ageMs, now)).toBe(expected)
  })

  it.each([24 * hourMs, 26 * hourMs])('falls back to the date and time at %d ms old', (ageMs) => {
    const timestamp = now - ageMs

    expect(formatRelativeTime(timestamp, now)).toBe(formatDateTime(timestamp))
  })
})

describe('formatShortTimestamp', () => {
  it('shows only the time for earlier today', () => {
    const timestamp = now - 2 * hourMs

    expect(formatShortTimestamp(timestamp, now)).toBe(formatTime(timestamp))
  })

  it('adds the date for yesterday, even when only minutes ago', () => {
    const justAfterMidnight = new Date(2025, 5, 16, 0, 5).getTime()
    const beforeMidnight = new Date(2025, 5, 15, 23, 55).getTime()

    expect(formatShortTimestamp(beforeMidnight, justAfterMidnight)).toBe(
      formatDateTime(beforeMidnight),
    )
    expect(formatShortTimestamp(beforeMidnight, justAfterMidnight)).not.toBe(
      formatTime(beforeMidnight),
    )
  })
})
