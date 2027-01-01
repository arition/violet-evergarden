import type { CaptureKind, CaptureTier } from '@/lib/captureContract'
import { sanitizeCaptureUrl } from '@/lib/captureUrl'
import {
  emptyCaptureCounters,
  emptyExtensionMetrics,
  localDayKey,
  maxRecentActivity,
  tierKey,
  type CaptureCounters,
  type ExtensionMetrics,
  type QuarantineReason,
  type RecentActivityDropReason,
  type RecentActivityItem,
} from '@/lib/extensionStatus'
import { formatComparableHost } from '@/lib/hostAddress'

import { openDatabase, runReadWrite, settleRequest } from './indexedDb'

/**
 * Extension-origin IndexedDB store (`violet-metrics`) for local capture and delivery counters
 * and the privacy-redacted recent activity ring buffer.
 */

const databaseName = 'violet-metrics'
const stateStore = 'state'
/** Single key holding the persisted `ExtensionMetrics` record in `stateStore`. */
const stateKey = 'metrics'

/** Maximum length of a page title stored in the recent activity log, in Unicode code points. */
export const maxActivityTitleChars = 120

/** Redacted capture metadata recorded in the recent activity log. */
export interface ActivityCapture {
  tier: CaptureTier
  kind: CaptureKind
  /** Sanitized host name from `activityHost`. */
  host: string | null
  /** Page title; normalized and truncated again before saving. */
  title: string | null
  /** Serialized size of the capture in UTF-8 bytes. */
  byteSize: number
}

/** A capture accepted into the outbox. */
export interface QueuedActivity extends ActivityCapture {
  /** Optional ID stored on the outbox entry; generated automatically when omitted. */
  activityId?: string
}

/** A capture refused locally before reaching the outbox. */
export interface DroppedActivity extends ActivityCapture {
  reason: RecentActivityDropReason
}

/**
 * An outbox entry whose delivery attempt finished. `activityId` is null for legacy entries
 * queued before activity IDs were recorded; those create a fresh log entry on completion.
 */
export interface FinishedActivity extends ActivityCapture {
  activityId: string | null
}

/** A capture accepted by the server. */
export interface DeliveredActivity extends FinishedActivity {
  /** Wire bytes sent in the accepted request. */
  bytesSent: number
  /** Bytes skipped after a preflight hit; values above zero count as deduplicated. */
  savedBytes: number
}

/** A capture permanently refused by the server and set aside in the outbox. */
export interface QuarantinedActivity extends FinishedActivity {
  reason: QuarantineReason
}

/** Outcome fields applied when creating or finishing an activity log entry. */
type ActivityOutcomeUpdate = Pick<RecentActivityItem, 'outcome' | 'reason' | 'savedBytes'>

/**
 * Persists today and all-time capture and delivery counters plus the recent activity log in
 * extension-origin IndexedDB.
 *
 * Extension-origin IndexedDB is isolated from web pages and content scripts, unlike
 * `browser.storage.local` on Firefox, so redacted host names and titles stay here. Every
 * mutation reads and writes inside a single `readwrite` transaction so concurrent calls are
 * serialized by IndexedDB without losing counts. Callers must exclude private-window events.
 */
export class ExtensionMetricsStore {
  private readonly database: IDBDatabase
  private readonly now: () => number

  private constructor(database: IDBDatabase, now: () => number) {
    this.database = database
    this.now = now
  }

  /** Opens or creates the metrics database, fixing `startedAt` on initial creation. */
  static async open(
    factory: IDBFactory = indexedDB,
    now: () => number = Date.now,
  ): Promise<ExtensionMetricsStore> {
    const database = await openDatabase(factory, databaseName, 1, (db) => {
      const store = db.createObjectStore(stateStore)
      store.put(emptyExtensionMetrics(now()), stateKey)
    })
    return new ExtensionMetricsStore(database, now)
  }

  /** Closes the IndexedDB connection. */
  close() {
    this.database.close()
  }

  /** Returns current metrics, zeroing `today` in memory once the stored local day has passed. */
  async snapshot(now = this.now()): Promise<ExtensionMetrics> {
    const transaction = this.database.transaction(stateStore, 'readonly')
    const stored = await settleRequest<ExtensionMetrics | undefined>(
      transaction.objectStore(stateStore).get(stateKey),
    )
    // Roll over in memory without writing; the next mutation persists the new day.
    return rollOverDay(stored ?? emptyExtensionMetrics(now), now)
  }

  /**
   * Records a capture accepted into the outbox and prepends a `queued` activity entry.
   * Returns the activity ID so delivery can later update the same entry in place.
   */
  async recordQueued(input: QueuedActivity, now = this.now()): Promise<string> {
    const id = input.activityId ?? crypto.randomUUID()
    await this.update(now, (metrics) => {
      updateCounters(metrics, (counters) => {
        counters.queued[tierKey(input.tier)][input.kind] += 1
      })
      metrics.lastCapturedAt = now
      prependActivity(
        metrics,
        buildActivityItem(id, input, now, {
          outcome: 'queued',
          reason: null,
          savedBytes: 0,
        }),
      )
    })
    return id
  }

  /** Records a capture refused locally before queueing and prepends a `dropped` activity entry. */
  async recordDropped(input: DroppedActivity, now = this.now()) {
    await this.update(now, (metrics) => {
      updateCounters(metrics, (counters) => {
        counters.dropped += 1
      })
      prependActivity(
        metrics,
        buildActivityItem(crypto.randomUUID(), input, now, {
          outcome: 'dropped',
          reason: input.reason,
          savedBytes: 0,
        }),
      )
    })
  }

  /**
   * Records an accepted delivery and its wire bytes. When `savedBytes` is above zero, also
   * increments preflight deduplication counters and marks the activity entry `deduped`.
   */
  async recordDelivered(input: DeliveredActivity, now = this.now()) {
    const isDeduped = input.savedBytes > 0
    await this.update(now, (metrics) => {
      updateCounters(metrics, (counters) => {
        counters.delivered[tierKey(input.tier)][input.kind] += 1
        counters.bytesUploaded += input.bytesSent
        if (isDeduped) {
          counters.dedupHits += 1
          counters.bytesSaved += input.savedBytes
        }
      })
      metrics.lastDeliveredAt = now
      finishActivity(metrics, input, now, {
        outcome: isDeduped ? 'deduped' : 'delivered',
        reason: null,
        savedBytes: isDeduped ? input.savedBytes : 0,
      })
    })
  }

  /** Records a server-refused capture and updates its activity entry to `quarantined`. */
  async recordQuarantined(input: QuarantinedActivity, now = this.now()) {
    await this.update(now, (metrics) => {
      updateCounters(metrics, (counters) => {
        counters.quarantined += 1
      })
      finishActivity(metrics, input, now, {
        outcome: 'quarantined',
        reason: input.reason,
        savedBytes: 0,
      })
    })
  }

  /** Records a transient delivery failure that will be retried. */
  async recordRetry(now = this.now()) {
    await this.update(now, (metrics) => {
      updateCounters(metrics, (counters) => {
        counters.retries += 1
      })
    })
  }

  /**
   * Zeroes all counters, empties the recent activity log, and starts a new all-time window at
   * `now`. Returns the cleared metrics snapshot.
   */
  async reset(now = this.now()): Promise<ExtensionMetrics> {
    const cleared = emptyExtensionMetrics(now)
    await runReadWrite(this.database, stateStore, (transaction) => {
      transaction.objectStore(stateStore).put(cleared, stateKey)
    })
    return cleared
  }

  /**
   * Reads the stored record, rolls `today` over to `now`'s local day, applies `mutate`, and
   * saves the updated record within one `readwrite` transaction.
   */
  private async update(now: number, mutate: (metrics: ExtensionMetrics) => void) {
    await runReadWrite(this.database, stateStore, async (transaction) => {
      const store = transaction.objectStore(stateStore)
      const stored = await settleRequest<ExtensionMetrics | undefined>(store.get(stateKey))
      const metrics = rollOverDay(stored ?? emptyExtensionMetrics(now), now)
      mutate(metrics)
      store.put(metrics, stateKey)
    })
  }
}

/**
 * Extracts a canonical host name from a capture URL for the activity log, or returns null when
 * the input is not an accepted `http:` or `https:` URL. Passing through `sanitizeCaptureUrl`
 * and keeping only the host strips credentials, paths, query parameters, and fragments.
 */
export function activityHost(url: string | null | undefined): string | null {
  const sanitized = url ? sanitizeCaptureUrl(url) : null
  if (sanitized === null) {
    return null
  }
  return formatComparableHost(new URL(sanitized)) || null
}

/**
 * Normalizes a page title for the activity log by stripping null bytes, collapsing whitespace
 * runs into single spaces, and truncating to `maxActivityTitleChars` code points. Returns null
 * when empty.
 */
export function activityTitle(title: string | null | undefined): string | null {
  if (!title) {
    return null
  }
  const cleaned = title.replaceAll('\0', '').replace(/\s+/g, ' ').trim()
  if (cleaned === '') {
    return null
  }
  if (cleaned.length <= maxActivityTitleChars) {
    return cleaned
  }
  // Slice by code point so surrogate pairs (such as emoji) are never split in half.
  return Array.from(cleaned).slice(0, maxActivityTitleChars).join('').trimEnd()
}

/** Resets `today` counters whenever `now` falls on a different local calendar day than stored. */
function rollOverDay(metrics: ExtensionMetrics, now: number): ExtensionMetrics {
  const day = localDayKey(now)
  if (metrics.day !== day) {
    // Any calendar day change rolls over, including backward clock adjustments or time-zone shifts.
    metrics.day = day
    metrics.today = emptyCaptureCounters()
  }
  return metrics
}

/** Applies the same counter mutation to both `today` and `allTime` windows. */
function updateCounters(metrics: ExtensionMetrics, mutate: (counters: CaptureCounters) => void) {
  mutate(metrics.today)
  mutate(metrics.allTime)
}

/** Builds a new activity log entry, normalizing the title before storage. */
function buildActivityItem(
  id: string,
  capture: ActivityCapture,
  now: number,
  outcomeUpdate: ActivityOutcomeUpdate,
): RecentActivityItem {
  return {
    id,
    tier: capture.tier,
    kind: capture.kind,
    host: capture.host,
    title: activityTitle(capture.title),
    outcome: outcomeUpdate.outcome,
    reason: outcomeUpdate.reason,
    byteSize: capture.byteSize,
    savedBytes: outcomeUpdate.savedBytes,
    createdAt: now,
    updatedAt: now,
  }
}

/** Inserts an activity entry at the head of the log and evicts entries past `maxRecentActivity`. */
function prependActivity(metrics: ExtensionMetrics, item: RecentActivityItem) {
  metrics.recent = [item, ...metrics.recent.slice(0, maxRecentActivity - 1)]
}

/**
 * Updates an existing activity entry in place by `activityId`, preserving its position and
 * `createdAt` timestamp. If the entry aged out of the 20-item buffer or had no `activityId`,
 * prepends a fresh entry at the head so the latest delivery outcome remains visible.
 */
function finishActivity(
  metrics: ExtensionMetrics,
  capture: FinishedActivity,
  now: number,
  outcomeUpdate: ActivityOutcomeUpdate,
) {
  const index =
    capture.activityId === null
      ? -1
      : metrics.recent.findIndex((item) => item.id === capture.activityId)
  const existing = metrics.recent[index]
  if (existing !== undefined) {
    metrics.recent[index] = {
      ...existing,
      ...outcomeUpdate,
      byteSize: capture.byteSize,
      updatedAt: now,
    }
    return
  }
  prependActivity(
    metrics,
    buildActivityItem(capture.activityId ?? crypto.randomUUID(), capture, now, outcomeUpdate),
  )
}
