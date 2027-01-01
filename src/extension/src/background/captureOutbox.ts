import type { CaptureKind, QueuedCapture } from '@/lib/captureContract'
import type { OutboxLimits, OutboxSummary, QuarantineReason } from '@/lib/extensionStatus'

const mebibyte = 1024 * 1024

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
  /** Keeps a refusal out of automatic delivery. */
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
    const request = factory.open(databaseName, 1)
    request.onupgradeneeded = () => {
      const database = request.result
      // Auto-increment keys never repeat, so `seq` order is the order captures were queued.
      const entries = database.createObjectStore(entryStore, {
        keyPath: 'seq',
        autoIncrement: true,
      })
      entries.createIndex(pairingIndex, 'pairingId')
      database.createObjectStore(bodyStore)
    }
    const database = await settle(request)
    // Let a newer extension version upgrade the schema instead of waiting on this connection.
    database.onversionchange = () => database.close()
    return new CaptureOutbox(database, limits)
  }

  /** Closes the connection, as happens when the background context shuts down. */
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
    // The serialized body survives retries, worker restarts and adoption by another pairing.
    const body = JSON.stringify({
      ...capture.request,
      captureId: crypto.randomUUID(),
      capturedAt: new Date(now).toISOString(),
    })
    const byteSize = new TextEncoder().encode(body).byteLength
    if (byteSize > this.limits.maxEntryBytes) {
      return { ok: false, reason: 'too-large' }
    }
    const transaction = this.database.transaction([entryStore, bodyStore], 'readwrite')
    const done = complete(transaction)
    const entries = transaction.objectStore(entryStore)
    const existing = await settle<OutboxEntry[]>(entries.getAll())
    const usedBytes = existing.reduce((total, entry) => total + entry.byteSize, 0)
    if (
      existing.length >= this.limits.maxEntries ||
      usedBytes + byteSize > this.limits.maxTotalBytes
    ) {
      transaction.abort()
      await done.catch(() => undefined)
      return { ok: false, reason: 'full' }
    }
    const entry: Omit<OutboxEntry, 'seq'> = {
      serverOrigin: binding.serverOrigin,
      pairingId: binding.pairingId,
      kind: capture.kind,
      byteSize,
      quarantine: null,
    }
    try {
      const seq = Number(await settle(entries.add(entry)))
      transaction.objectStore(bodyStore).add(body, seq)
      await done
      return { ok: true, seq }
    } catch (error) {
      // The browser's own storage quota can run out before the outbox limits do.
      if (error instanceof DOMException && error.name === 'QuotaExceededError') {
        await done.catch(() => undefined)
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
    const entries = await settle<OutboxEntry[]>(index.getAll(binding.pairingId))
    const next = entries.find(
      (entry) => entry.serverOrigin === binding.serverOrigin && entry.quarantine === null,
    )
    if (next === undefined) {
      return null
    }
    const body = await settle<string | undefined>(transaction.objectStore(bodyStore).get(next.seq))
    return body === undefined ? null : { seq: next.seq, kind: next.kind, body }
  }

  /** Deletes a capture after the server accepted it. */
  async remove(seq: number) {
    await this.deleteEntries([seq])
  }

  /** Keeps a refused capture out of automatic delivery. */
  async quarantine(seq: number, reason: QuarantineReason) {
    const transaction = this.database.transaction(entryStore, 'readwrite')
    const done = complete(transaction)
    const entries = transaction.objectStore(entryStore)
    const entry = await settle<OutboxEntry | undefined>(entries.get(seq))
    if (entry !== undefined) {
      entries.put({ ...entry, quarantine: reason })
    }
    await done
  }

  /** Counts entries for settings. Pass null when the extension has no connection. */
  async summarize(binding: OutboxBinding | null): Promise<OutboxSummary> {
    const entries = await this.readEntries()
    const quarantined = new Map<QuarantineReason, number>()
    const held = new Map<string, number>()
    let pending = 0
    for (const entry of entries) {
      if (binding === null || !isBoundTo(entry, binding)) {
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
      usedBytes: entries.reduce((total, entry) => total + entry.byteSize, 0),
      limits: this.limits,
    }
  }

  /**
   * Moves captures held under an earlier pairing of the same server origin to the current
   * pairing, keeping their queue order. Captures for any other origin are never moved.
   */
  async adoptHeld(binding: OutboxBinding): Promise<number> {
    const transaction = this.database.transaction(entryStore, 'readwrite')
    const done = complete(transaction)
    const entries = transaction.objectStore(entryStore)
    const all = await settle<OutboxEntry[]>(entries.getAll())
    const adopted = all.filter(
      (entry) =>
        entry.serverOrigin === binding.serverOrigin && entry.pairingId !== binding.pairingId,
    )
    for (const entry of adopted) {
      entries.put({ ...entry, pairingId: binding.pairingId })
    }
    await done
    return adopted.length
  }

  /** Lets the owner retry conflicts without changing any saved bytes or other refusals. */
  async retryConflicts(binding: OutboxBinding): Promise<number> {
    const transaction = this.database.transaction(entryStore, 'readwrite')
    const done = complete(transaction)
    const entries = transaction.objectStore(entryStore)
    const rows = await settle<OutboxEntry[]>(entries.index(pairingIndex).getAll(binding.pairingId))
    const conflicts = rows.filter(
      (entry) => isBoundTo(entry, binding) && entry.quarantine === 'conflict',
    )
    for (const entry of conflicts) {
      entries.put({ ...entry, quarantine: null })
    }
    await done
    return conflicts.length
  }

  /** Deletes every capture for a server origin that is not bound to the current pairing. */
  async discardHeld(serverOrigin: string, binding: OutboxBinding | null): Promise<number> {
    const entries = await this.readEntries()
    const seqs = entries
      .filter(
        (entry) =>
          entry.serverOrigin === serverOrigin && (binding === null || !isBoundTo(entry, binding)),
      )
      .map((entry) => entry.seq)
    await this.deleteEntries(seqs)
    return seqs.length
  }

  /** Deletes the refused captures of the current pairing. */
  async discardQuarantined(binding: OutboxBinding): Promise<number> {
    const entries = await this.readEntries()
    const seqs = entries
      .filter((entry) => isBoundTo(entry, binding) && entry.quarantine !== null)
      .map((entry) => entry.seq)
    await this.deleteEntries(seqs)
    return seqs.length
  }

  /** Reads every metadata row, without bodies. */
  private async readEntries(): Promise<OutboxEntry[]> {
    const transaction = this.database.transaction(entryStore, 'readonly')
    return settle<OutboxEntry[]>(transaction.objectStore(entryStore).getAll())
  }

  /** Deletes entries and their bodies together in one transaction. */
  private async deleteEntries(seqs: number[]) {
    if (seqs.length === 0) {
      return
    }
    const transaction = this.database.transaction([entryStore, bodyStore], 'readwrite')
    const done = complete(transaction)
    for (const seq of seqs) {
      transaction.objectStore(entryStore).delete(seq)
      transaction.objectStore(bodyStore).delete(seq)
    }
    await done
  }
}

/** Whether an entry belongs to exactly this server origin and pairing. */
export function isBoundTo(entry: OutboxBinding, binding: OutboxBinding): boolean {
  return entry.serverOrigin === binding.serverOrigin && entry.pairingId === binding.pairingId
}

/** Resolves with a request's result or rejects with its error. */
function settle<T>(request: IDBRequest<T>): Promise<T> {
  return new Promise((resolve, reject) => {
    request.onsuccess = () => resolve(request.result)
    request.onerror = () => reject(request.error)
  })
}

/** Resolves once a transaction commits, or rejects if it aborts or fails. */
function complete(transaction: IDBTransaction): Promise<void> {
  return new Promise((resolve, reject) => {
    transaction.oncomplete = () => resolve()
    transaction.onabort = () =>
      reject(transaction.error ?? new DOMException('Aborted', 'AbortError'))
    transaction.onerror = () => reject(transaction.error)
  })
}
