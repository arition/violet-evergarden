import type { CaptureKind, QueuedCapture } from '@/lib/captureContract'
import type { OutboxLimits, OutboxSummary, QuarantineReason } from '@/lib/extensionStatus'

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

/** Result of adding a capture to the outbox. */
export type EnqueueResult = { ok: true; seq: number } | { ok: false; reason: 'full' | 'too-large' }

/** The oldest capture that is ready to send for a binding. */
export interface OutboxDelivery {
  seq: number
  kind: CaptureKind
  body: string
}

/** Metadata row. The body lives in its own store so scanning metadata stays cheap. */
interface OutboxEntry {
  seq: number
  serverOrigin: string
  pairingId: string
  kind: CaptureKind
  byteSize: number
  /** Keeps a refused capture out of automatic delivery. */
  quarantine: QuarantineReason | null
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
    const byteSize = textEncoder.encode(body).byteLength
    if (byteSize > this.limits.maxEntryBytes) {
      return { ok: false, reason: 'too-large' }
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
        return { ok: false, reason: 'full' }
      }
      const entry: Omit<OutboxEntry, 'seq'> = {
        serverOrigin: binding.serverOrigin,
        pairingId: binding.pairingId,
        kind: capture.kind,
        byteSize,
        quarantine: null,
      }
      const seq = Number(await settleRequest(entries.add(entry)))
      transaction.objectStore(bodyStore).add(body, seq)
      await completion
      return { ok: true, seq }
    } catch (error) {
      await abortTransaction(transaction, completion)
      // The browser's own storage quota can run out before the outbox limits do.
      if (error instanceof DOMException && error.name === 'QuotaExceededError') {
        return { ok: false, reason: 'full' }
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
    return body === undefined ? null : { seq: next.seq, kind: next.kind, body }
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

  /** Counts entries for settings. Pass null when the extension has no active connection. */
  async summarize(binding: OutboxBinding | null): Promise<OutboxSummary> {
    const entries = await this.readEntries()
    const quarantined = new Map<QuarantineReason, number>()
    const held = new Map<string, number>()
    let pending = 0
    for (const entry of entries) {
      if (!isBoundTo(entry, binding)) {
        held.set(entry.serverOrigin, (held.get(entry.serverOrigin) ?? 0) + 1)
      } else if (entry.quarantine === null) {
        pending += 1
      } else {
        quarantined.set(entry.quarantine, (quarantined.get(entry.quarantine) ?? 0) + 1)
      }
    }
    return {
      pending,
      // Entries do not record their tier yet, so every pending capture counts as Stream.
      pendingByTier: { stream: pending, vault: 0 },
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

/** Sums serialized byte sizes across outbox metadata rows. */
function sumEntryBytes(entries: readonly OutboxEntry[]): number {
  return entries.reduce((total, entry) => total + entry.byteSize, 0)
}
