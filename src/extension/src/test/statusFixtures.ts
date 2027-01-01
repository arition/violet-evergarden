import { emptyExtensionMetrics } from '@/lib/extensionStatus'
import type { ExtensionStatus, OutboxSummary } from '@/lib/extensionStatus'

/**
 * Shared `ExtensionStatus` and `OutboxSummary` builders for unit tests.
 */

/** Fixed timestamp used by status test fixtures. */
export const statusFixtureNow = new Date(2025, 5, 15, 14, 30).getTime()

const oneHourMs = 60 * 60 * 1000

/** Builds an empty outbox summary with default test limits and optional top-level overrides. */
export function buildOutboxSummary(overrides: Partial<OutboxSummary> = {}): OutboxSummary {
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

/**
 * Builds a paired, healthy, idle extension status with website access granted and zero captures,
 * applying optional top-level overrides.
 */
export function buildExtensionStatus(overrides: Partial<ExtensionStatus> = {}): ExtensionStatus {
  return {
    connection: {
      serverOrigin: 'https://violet.example.test',
      deviceName: 'Laptop',
      connectedAt: statusFixtureNow - oneHourMs,
    },
    issue: null,
    pairing: null,
    outbox: buildOutboxSummary(),
    delivery: null,
    passiveCapture: { paused: false, rules: [] },
    websiteAccess: true,
    syncing: false,
    metrics: emptyExtensionMetrics(statusFixtureNow),
    ...overrides,
  }
}
