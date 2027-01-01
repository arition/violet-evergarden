import type { CaptureKind, CaptureTier, QueuedCapture } from '@/lib/captureContract'
import {
  tierKey,
  type OutboxLimits,
  type OutboxSummary,
  type PendingByTier,
  type QuarantineReason,
} from '@/lib/extensionStatus'
import { activityHost, activityTitle } from './extensionMetrics'
import {
  abortTransaction,
  completeTransaction,
  openDatabase,
  runReadWrite,
  settleRequest,
} from './indexedDb'

/**
 * Extension-origin IndexedDB outbox (`violet-outbox`) that persists captures before upload and
 * isolates entries by server origin and device pairing.
 */

const mebibyte = 1024 * 1024
const textEncoder = new TextEncoder()

/** Returns the UTF-8 byte length of `text`. */
export function utf8ByteLength(text: string): number {
  return textEncoder.encode(text).byteLength
}

/** Default outbox bounds. The per-entry limit matches the backend's 64 MiB capture body limit. */
export const defaultOutboxLimits: OutboxLimits = {
  maxEntries: 500,
  maxEntryBytes: 64 * mebibyte,
  maxTotalBytes: 256 * mebibyte,
}

/** The server origin and local pairing that a queued capture may be sent to. */
export interface OutboxBinding {
  serverOrigin: string
  pairingId: string
}

/** Metadata returned when a capture is accepted into the outbox. */
export interface AcceptedEnqueueResult {
  ok: true
  seq: number
  activityId: string
  byteSize: number
}

/**
 * Result of adding a capture to the outbox. Both outcomes include `byteSize` (UTF-8 byte length
 * of the serialized request body) so callers can record the size of refused captures. Accepted
 * captures also return the `activityId` stored on the entry.
 */
export type EnqueueResult =
  | AcceptedEnqueueResult
  | { ok: false; reason: 'full' | 'too-large'; byteSize: number }

/** Redacted description of a capture for the recent activity log. */
export interface CaptureDescription {
  tier: CaptureTier
  kind: CaptureKind
  /** Sanitized host name of the captured page, from `activityHost`. */
  host: string | null
  /** Normalized, truncated page title, from `activityTitle`. */
  title: string | null
}

/**
 * Oldest deliverable capture for a binding, with the metadata needed to record its outcome.
 * Legacy entries queued without an activity ID report `activityId: null`.
 */
export interface OutboxDelivery extends CaptureDescription {
  seq: number
  body: string
  activityId: string | null
  byteSize: number
}

/**
 * Metadata row in `entries`. Request bodies live in `bodies` so metadata scans stay cheap.
 *
 * Legacy rows lack `tier`, `activityId`, `host`, and `title`; IndexedDB stores these optional
 * fields on newer rows without a schema upgrade.
 */
interface OutboxEntry {
  seq: number
  serverOrigin: string
  pairingId: string
  kind: CaptureKind
  byteSize: number
  /** Keeps a refused capture out of automatic delivery. */
  quarantine: QuarantineReason | null
  tier?: CaptureTier
  activityId?: string
  host?: string | null
  title?: string | null
}

const databaseName = 'violet-outbox'
const entryStore = 'entries'
const bodyStore = 'bodies'
const pairingIndex = 'by-pairing'

/**
 * Persistent first-in, first-out queue of captures waiting for the server.
 *
 * Every capture is written here before any upload starts, so a closed browser or a suspended
 * MV3 service worker loses nothing. Each entry is bound to the server origin and pairing that
 * were active when it was queued, and delivery only reads entries for the current binding.
 */
export class CaptureOutbox {
  private readonly database: IDBDatabase
  readonly limits: OutboxLimits

  private constructor(database: IDBDatabase, limits: OutboxLimits) {
    this.database = database
    this.limits = limits
  }

  /** Opens or creates the outbox database. */
  static async open(
    factory: IDBFactory = indexedDB,
    limits: OutboxLimits = defaultOutboxLimits,
  ): Promise<CaptureOutbox> {
    const database = await openDatabase(factory, databaseName, 1, (db) => {
      // Auto-increment keys never repeat, so `seq` order matches queue order.
      const entries = db.createObjectStore(entryStore, {
        keyPath: 'seq',
        autoIncrement: true,
      })
      entries.createIndex(pairingIndex, 'pairingId')
      db.createObjectStore(bodyStore)
    })
    return new CaptureOutbox(database, limits)
  }

  /** Closes the IndexedDB connection. */
  close() {
    this.database.close()
  }

  /**
   * Serializes and stores a capture for later delivery.
   *
   * The size check and the write share one transaction, so concurrent callers cannot push the
   * outbox past its limits. A full outbox refuses the new capture and keeps older ones.
   */
  async enqueue(
    binding: OutboxBinding,
    capture: QueuedCapture,
    now = Date.now(),
  ): Promise<EnqueueResult> {
    // The serialized body survives retries, worker restarts, and adoption by another pairing.
    const body = JSON.stringify({
      ...capture.request,
      captureId: crypto.randomUUID(),
      capturedAt: new Date(now).toISOString(),
    })
    const byteSize = utf8ByteLength(body)
    if (byteSize > this.limits.maxEntryBytes) {
      return { ok: false, reason: 'too-large', byteSize }
    }
    const transaction = this.database.transaction([entryStore, bodyStore], 'readwrite')
    const completion = completeTransaction(transaction)
    try {
      const entries = transaction.objectStore(entryStore)
      const existing = await settleRequest<OutboxEntry[]>(entries.getAll())
      if (
        existing.length >= this.limits.maxEntries ||
        sumEntryBytes(existing) + byteSize > this.limits.maxTotalBytes
      ) {
        await abortTransaction(transaction, completion)
        return { ok: false, reason: 'full', byteSize }
      }
      const activityId = crypto.randomUUID()
      const entry: Omit<OutboxEntry, 'seq'> = {
        ...describeCapture(capture),
        serverOrigin: binding.serverOrigin,
        pairingId: binding.pairingId,
        byteSize,
        quarantine: null,
        activityId,
      }
      const seq = Number(await settleRequest(entries.add(entry)))
      transaction.objectStore(bodyStore).add(body, seq)
      await completion
      return { ok: true, seq, activityId, byteSize }
    } catch (error) {
      await abortTransaction(transaction, completion)
      // The browser's own storage quota can run out before the outbox limits do.
      if (error instanceof DOMException && error.name === 'QuotaExceededError') {
        return { ok: false, reason: 'full', byteSize }
      }
      throw error
    }
  }

  /** Returns the oldest capture for this binding that the server has not refused. */
  async nextDelivery(binding: OutboxBinding): Promise<OutboxDelivery | null> {
    const transaction = this.database.transaction([entryStore, bodyStore], 'readonly')
    const index = transaction.objectStore(entryStore).index(pairingIndex)
    // The index orders entries with the same pairing ID by primary key, which is queue order.
    const entries = await settleRequest<OutboxEntry[]>(index.getAll(binding.pairingId))
    const next = entries.find(
      (entry) => entry.serverOrigin === binding.serverOrigin && entry.quarantine === null,
    )
    if (next === undefined) {
      return null
    }
    const body = await settleRequest<string | undefined>(
      transaction.objectStore(bodyStore).get(next.seq),
    )
    if (body === undefined) {
      return null
    }
    return {
      ...describeEntry(next, body),
      seq: next.seq,
      body,
      byteSize: next.byteSize,
      activityId: next.activityId ?? null,
    }
  }

  /** Deletes a capture after the server accepted it. */
  async remove(seq: number) {
    await this.deleteEntries([seq])
  }

  /** Keeps a refused capture out of automatic delivery. */
  async quarantine(seq: number, reason: QuarantineReason) {
    await runReadWrite(this.database, entryStore, async (transaction) => {
      const entries = transaction.objectStore(entryStore)
      const entry = await settleRequest<OutboxEntry | undefined>(entries.get(seq))
      if (entry !== undefined) {
        entries.put({ ...entry, quarantine: reason })
      }
    })
  }

  /** Summarizes pending, quarantined, and held entries. Pass null when unpaired. */
  async summarize(binding: OutboxBinding | null): Promise<OutboxSummary> {
    const entries = await this.readEntries()
    const quarantined = new Map<QuarantineReason, number>()
    const held = new Map<string, number>()
    const pendingByTier: PendingByTier = { stream: 0, vault: 0 }
    let pending = 0
    for (const entry of entries) {
      if (!isBoundTo(entry, binding)) {
        held.set(entry.serverOrigin, (held.get(entry.serverOrigin) ?? 0) + 1)
      } else if (entry.quarantine === null) {
        pending += 1
        // Legacy rows have no stored tier and count as Stream.
        pendingByTier[tierKey(entry.tier ?? 'Stream')] += 1
      } else {
        quarantined.set(entry.quarantine, (quarantined.get(entry.quarantine) ?? 0) + 1)
      }
    }
    return {
      pending,
      pendingByTier,
      quarantined: [...quarantined].map(([reason, count]) => ({ reason, count })),
      held: [...held].map(([serverOrigin, count]) => ({ serverOrigin, count })),
      entryCount: entries.length,
      usedBytes: sumEntryBytes(entries),
      limits: this.limits,
    }
  }

  /**
   * Moves captures held under an earlier pairing of the same server origin to the current
   * pairing, keeping their queue order. Captures for any other origin stay untouched.
   */
  async adoptHeld(binding: OutboxBinding): Promise<number> {
    return runReadWrite(this.database, entryStore, async (transaction) => {
      const entries = transaction.objectStore(entryStore)
      const all = await settleRequest<OutboxEntry[]>(entries.getAll())
      const adopted = all.filter(
        (entry) =>
          entry.serverOrigin === binding.serverOrigin && entry.pairingId !== binding.pairingId,
      )
      for (const entry of adopted) {
        entries.put({ ...entry, pairingId: binding.pairingId })
      }
      return adopted.length
    })
  }

  /** Clears `conflict` quarantines for this binding so delivery tries them again. */
  async retryConflicts(binding: OutboxBinding): Promise<number> {
    return runReadWrite(this.database, entryStore, async (transaction) => {
      const entries = transaction.objectStore(entryStore)
      const rows = await settleRequest<OutboxEntry[]>(
        entries.index(pairingIndex).getAll(binding.pairingId),
      )
      const conflicts = rows.filter(
        (entry) => isBoundTo(entry, binding) && entry.quarantine === 'conflict',
      )
      for (const entry of conflicts) {
        entries.put({ ...entry, quarantine: null })
      }
      return conflicts.length
    })
  }

  /** Deletes every capture for a server origin that is not bound to the current pairing. */
  async discardHeld(serverOrigin: string, binding: OutboxBinding | null): Promise<number> {
    return this.discardEntries(
      (entry) => entry.serverOrigin === serverOrigin && !isBoundTo(entry, binding),
    )
  }

  /** Deletes the refused captures of the current pairing. */
  async discardQuarantined(binding: OutboxBinding): Promise<number> {
    return this.discardEntries((entry) => isBoundTo(entry, binding) && entry.quarantine !== null)
  }

  /** Deletes all entries matching `shouldDiscard` and returns how many were removed. */
  private async discardEntries(shouldDiscard: (entry: OutboxEntry) => boolean): Promise<number> {
    const entries = await this.readEntries()
    const seqs = entries.filter(shouldDiscard).map((entry) => entry.seq)
    await this.deleteEntries(seqs)
    return seqs.length
  }

  /** Reads every metadata row, without bodies. */
  private async readEntries(): Promise<OutboxEntry[]> {
    const transaction = this.database.transaction(entryStore, 'readonly')
    return settleRequest<OutboxEntry[]>(transaction.objectStore(entryStore).getAll())
  }

  /** Deletes entries and their bodies together in one transaction. */
  private async deleteEntries(seqs: number[]) {
    if (seqs.length === 0) {
      return
    }
    await runReadWrite(this.database, [entryStore, bodyStore], (transaction) => {
      const entries = transaction.objectStore(entryStore)
      const bodies = transaction.objectStore(bodyStore)
      for (const seq of seqs) {
        entries.delete(seq)
        bodies.delete(seq)
      }
    })
  }
}

/** Whether an entry belongs to the active server origin and pairing. */
export function isBoundTo(entry: OutboxBinding, binding: OutboxBinding | null): boolean {
  return (
    binding !== null &&
    entry.serverOrigin === binding.serverOrigin &&
    entry.pairingId === binding.pairingId
  )
}

/**
 * Describes a capture for the recent activity log. Webpages prefer their canonical URL over the
 * page URL, and images prefer their source page URL over the image URL.
 */
export function describeCapture(capture: QueuedCapture): CaptureDescription {
  const preferredUrl =
    capture.kind === 'webpage' ? capture.request.canonicalUrl : capture.request.sourcePageUrl
  return {
    tier: capture.request.tier === 'Vault' ? 'Vault' : 'Stream',
    kind: capture.kind,
    host: activityHost(preferredUrl) ?? activityHost(capture.request.url),
    title: activityTitle(capture.request.title),
  }
}

/**
 * Returns the stored description of an outbox entry, or recovers it from the serialized request
 * body for legacy rows queued without tier metadata.
 */
function describeEntry(entry: OutboxEntry, body: string): CaptureDescription {
  if (entry.tier === undefined) {
    return describeStoredBody(entry.kind, body)
  }
  return {
    tier: entry.tier,
    kind: entry.kind,
    host: entry.host ?? null,
    title: entry.title ?? null,
  }
}

/** Returns `value` when it is a string, or null for any other JSON value. */
function readString(value: unknown): string | null {
  return typeof value === 'string' ? value : null
}

/**
 * Rebuilds the description of a legacy row from its serialized request body. Unparseable or
 * non-object JSON defaults to a Stream capture with no host or title.
 */
function describeStoredBody(kind: CaptureKind, body: string): CaptureDescription {
  let parsed: unknown
  try {
    parsed = JSON.parse(body)
  } catch {
    parsed = null
  }
  if (typeof parsed !== 'object' || parsed === null || Array.isArray(parsed)) {
    return { tier: 'Stream', kind, host: null, title: null }
  }
  const record = parsed as Record<string, unknown>
  const tier: CaptureTier = record.tier === 'Vault' ? 'Vault' : 'Stream'
  const title = readString(record.title)
  if (kind === 'webpage') {
    return describeCapture({
      kind,
      request: {
        tier,
        url: readString(record.url) ?? '',
        canonicalUrl: readString(record.canonicalUrl),
        title,
      },
    })
  }
  return describeCapture({
    kind,
    request: {
      tier,
      url: readString(record.url),
      sourcePageUrl: readString(record.sourcePageUrl),
      title,
    },
  })
}

/** Sums serialized byte sizes across outbox metadata rows. */
function sumEntryBytes(entries: readonly OutboxEntry[]): number {
  return entries.reduce((total, entry) => total + entry.byteSize, 0)
}
