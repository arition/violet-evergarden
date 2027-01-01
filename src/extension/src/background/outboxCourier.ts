import { browser } from 'wxt/browser'
import { captureRoutes, preflightRoute } from '@/lib/captureContract'
import type { ImageCaptureRequest, PreflightRequest, PreflightResult } from '@/lib/captureContract'
import { deliveryProblems } from '@/lib/extensionStatus'
import type { DeliveryProblem, DeliveryStatus, QuarantineReason } from '@/lib/extensionStatus'
import { parseServerOrigin } from '@/lib/serverOrigin'
import { utf8ByteLength } from './captureOutbox'
import type { CaptureOutbox, OutboxDelivery } from './captureOutbox'
import {
  bindingOf,
  loadConnection,
  rejectConnection,
  rememberVisualSnapshotSetting,
} from './deviceConnection'
import type { DeviceConnection } from './deviceConnection'
import { postToServer } from './serverApi'
import type { ServerResult } from './serverApi'

/**
 * FIFO background delivery courier (`OutboxCourier`) for queued captures, including image
 * preflight deduplication, exponential retry backoff, quarantine handling, and lifecycle hooks.
 */

/** Wakes the background after a failure or an interrupted upload. */
export const outboxRetryAlarm = 'violet-outbox-retry'

const deliveryStatusKey = 'violet:outboxDelivery'
const captureTimeoutMs = 30_000
const preflightTimeoutMs = 10_000
/** Chrome does not fire alarms sooner than 30 seconds after they are set. */
const minRetryDelayMs = 30_000
const maxRetryDelayMs = 30 * 60_000

/** A capture the server accepted, reported through `OutboxCourierHooks.onDelivered`. */
export interface DeliveredEvent {
  delivery: OutboxDelivery
  /** True when preflight found the image on the server and only its hash was sent. */
  deduped: boolean
  /** UTF-8 byte length of the request body the server accepted. */
  bytesSent: number
  /** Bytes saved by sending a hash-only reference instead of the full body, or zero otherwise. */
  savedBytes: number
  /** Timestamp (ms since epoch) when the delivery completed. */
  at: number
}

/** A capture the server refused, which now waits in quarantine for the owner. */
export interface QuarantinedEvent {
  delivery: OutboxDelivery
  reason: QuarantineReason
  /** Timestamp (ms since epoch) when the capture was quarantined. */
  at: number
}

/** A transient failure that stopped the drain. The capture stays queued for a later attempt. */
export interface RetryEvent {
  delivery: OutboxDelivery
  problem: DeliveryProblem
  /** Timestamp (ms since epoch) when the retry was scheduled. */
  at: number
}

/** Notification emitted when the server rejects the Device Token (`401`). */
export interface CredentialsRejectedEvent {
  /** Timestamp (ms since epoch) when the connection was rejected. */
  at: number
}

/**
 * Optional lifecycle callbacks for outbox delivery.
 *
 * The courier awaits each callback and ignores any error it throws or rejects with, so a failing
 * observer cannot stop or reorder delivery.
 */
export interface OutboxCourierHooks {
  /** Called with `true` when a drain starts and with `false` once it settles. */
  onDeliveryStateChange?: (isDelivering: boolean) => void | Promise<void>
  /** Called after an accepted capture has left the outbox. */
  onDelivered?: (event: DeliveredEvent) => void | Promise<void>
  /** Called after a refused capture has been quarantined. */
  onQuarantined?: (event: QuarantinedEvent) => void | Promise<void>
  /** Called after a transient failure has been recorded and the retry scheduled. */
  onRetry?: (event: RetryEvent) => void | Promise<void>
  /** Called after the server rejected the Device Token (`401`) and the connection was dropped. */
  onCredentialsRejected?: (event: CredentialsRejectedEvent) => void | Promise<void>
}

/** Server answer to one capture, with the size of the body that produced it. */
interface SentCapture {
  result: ServerResult<unknown>
  deduped: boolean
  bytesSent: number
  savedBytes: number
}

/** How one delivery attempt ended. */
type AttemptOutcome =
  | { kind: 'delivered' }
  | { kind: 'quarantine'; reason: QuarantineReason }
  | { kind: 'credentials-rejected' }
  | { kind: 'retry'; problem: DeliveryProblem; retryAfterSeconds: number | null }

/**
 * Picks the wait before retry number `failures`: doubling from 30 seconds up to 30 minutes,
 * with random jitter across the upper half so several devices do not retry in step.
 */
export function retryDelayMs(failures: number, random: () => number = Math.random): number {
  const ceiling = Math.min(maxRetryDelayMs, minRetryDelayMs * 2 ** Math.max(0, failures - 1))
  return Math.max(minRetryDelayMs, Math.round(ceiling / 2 + (random() * ceiling) / 2))
}

/** Reads the stored delivery problem, ignoring a record that does not have the expected shape. */
export async function loadDeliveryStatus(): Promise<DeliveryStatus | null> {
  const stored: unknown = (await browser.storage.local.get(deliveryStatusKey))[deliveryStatusKey]
  return isDeliveryStatus(stored) ? stored : null
}

/** Forgets any delivery problem and cancels the retry alarm. */
export async function clearDeliveryStatus() {
  await browser.storage.local.remove(deliveryStatusKey)
  await browser.alarms.clear(outboxRetryAlarm)
}

/**
 * Sends queued captures to the paired server, oldest first.
 *
 * Only one drain runs at a time in the background, and a request made during a drain runs one
 * more pass afterwards so a capture queued at the last moment is not left waiting. A drain
 * stops at the first failure that is not specific to one capture, keeping later captures behind
 * it in order, and sets an alarm for the next attempt.
 */
export class OutboxCourier {
  private readonly outbox: CaptureOutbox
  private readonly now: () => number
  private readonly random: () => number
  private readonly hooks: OutboxCourierHooks
  private running: Promise<void> | null = null
  private isDraining = false
  private shouldRunAgain = false
  private shouldForceAgain = false

  constructor(
    outbox: CaptureOutbox,
    now: () => number = Date.now,
    random: () => number = Math.random,
    hooks: OutboxCourierHooks = {},
  ) {
    this.outbox = outbox
    this.now = now
    this.random = random
    this.hooks = hooks
  }

  /** True from the moment a drain starts until it settles, including any follow-up passes. */
  get isDelivering(): boolean {
    return this.isDraining
  }

  /**
   * Starts or joins a drain. Pass `force` to ignore a pending backoff, for example when the
   * owner presses Send now. Alarms always respect the stored deadline.
   */
  deliver(options: { force?: boolean } = {}): Promise<void> {
    const force = options.force === true
    if (this.running !== null) {
      this.shouldRunAgain = true
      this.shouldForceAgain ||= force
      return this.running
    }
    // Set before the drain body runs so the start hook already sees `isDelivering` as true.
    this.isDraining = true
    this.running = (async () => {
      try {
        await this.notify(this.hooks.onDeliveryStateChange, true)
        let passIsForced = force
        do {
          this.shouldRunAgain = false
          this.shouldForceAgain = false
          await this.drain(passIsForced)
          // A follow-up pass skips a backoff set by this pass only if a joining caller forced it.
          passIsForced = this.shouldForceAgain
        } while (this.shouldRunAgain)
      } finally {
        this.running = null
        this.isDraining = false
        await this.notify(this.hooks.onDeliveryStateChange, false)
      }
    })()
    return this.running
  }

  /** Runs an optional hook and swallows its errors so observers cannot break delivery. */
  private async notify<T>(hook: ((value: T) => void | Promise<void>) | undefined, value: T) {
    try {
      await hook?.(value)
    } catch {
      // Metrics and badges are best effort; the outbox state is already saved.
    }
  }

  /** Sends captures for the current pairing until the outbox is empty or an attempt fails. */
  private async drain(force: boolean) {
    const connection = await loadConnection()
    if (connection === null) {
      await clearDeliveryStatus()
      return
    }
    const status = await loadDeliveryStatus()
    if (!force && status !== null) {
      if (status.nextAttemptAt === null) {
        await browser.alarms.clear(outboxRetryAlarm)
        return
      }
      if (status.nextAttemptAt > this.now()) {
        // A restart can lose the retry alarm, or leave a recovery alarm in its place.
        const alarm = await browser.alarms.get(outboxRetryAlarm)
        if (alarm?.scheduledTime !== status.nextAttemptAt || alarm.periodInMinutes !== undefined) {
          await browser.alarms.create(outboxRetryAlarm, { when: status.nextAttemptAt })
        }
        return
      }
    }
    const parsed = parseServerOrigin(connection.serverOrigin)
    if (
      !parsed.ok ||
      !(await browser.permissions.contains({ origins: [parsed.server.permissionPattern] }))
    ) {
      // Retrying cannot help until the owner grants access again in settings.
      await this.recordFailure(status, 'permission-missing', null, false)
      return
    }

    const binding = bindingOf(connection)
    // Backoff grows only across consecutive failures; a delivered capture starts it over.
    let previous = status
    let recoveryArmed = false
    for (;;) {
      const current = await loadConnection()
      if (current?.pairingId !== connection.pairingId) {
        // The owner disconnected or paired again; never send old captures with a new pairing.
        return
      }
      const delivery = await this.outbox.nextDelivery(binding)
      if (delivery === null) {
        await clearDeliveryStatus()
        return
      }
      if (!recoveryArmed) {
        // A worker can stop mid-fetch. Keep waking it until the drain finishes or a failure
        // replaces this alarm with a one-shot retry. A slow upload can outlast the first tick.
        await browser.alarms.create(outboxRetryAlarm, { periodInMinutes: minRetryDelayMs / 60_000 })
        if (status?.nextAttemptAt === null) {
          await browser.storage.local.remove(deliveryStatusKey)
        }
        recoveryArmed = true
      }
      const sent = await sendCapture(connection, delivery)
      if (sent === null) {
        return
      }
      const outcome = classifyAttempt(sent.result)
      // Keep acknowledgements, but don't apply an old server's refusal or retry delay to a new pairing.
      if (
        outcome.kind !== 'delivered' &&
        (await loadConnection())?.pairingId !== connection.pairingId
      ) {
        return
      }
      const at = this.now()
      switch (outcome.kind) {
        case 'delivered':
          await this.outbox.remove(delivery.seq)
          previous = null
          await this.notify(this.hooks.onDelivered, {
            delivery,
            deduped: sent.deduped,
            bytesSent: sent.bytesSent,
            savedBytes: sent.savedBytes,
            at,
          })
          break
        case 'quarantine':
          await this.outbox.quarantine(delivery.seq, outcome.reason)
          await this.notify(this.hooks.onQuarantined, {
            delivery,
            reason: outcome.reason,
            at,
          })
          break
        case 'credentials-rejected':
          await rejectConnection(connection, at)
          await clearDeliveryStatus()
          await this.notify(this.hooks.onCredentialsRejected, { at })
          return
        case 'retry':
          await this.recordFailure(previous, outcome.problem, outcome.retryAfterSeconds, true, at)
          await this.notify(this.hooks.onRetry, {
            delivery,
            problem: outcome.problem,
            at,
          })
          return
      }
    }
  }

  /** Stores the failure and, when retrying can help, schedules the retry alarm. */
  private async recordFailure(
    previous: DeliveryStatus | null,
    problem: DeliveryProblem,
    retryAfterSeconds: number | null,
    shouldRetry: boolean,
    at: number = this.now(),
  ) {
    const failures = (previous?.failures ?? 0) + 1
    const delay = Math.max(retryDelayMs(failures, this.random), (retryAfterSeconds ?? 0) * 1000)
    const nextAttemptAt = shouldRetry ? at + delay : null
    const status: DeliveryStatus = { problem, failures, nextAttemptAt }
    await browser.storage.local.set({ [deliveryStatusKey]: status })
    if (nextAttemptAt === null) {
      await browser.alarms.clear(outboxRetryAlarm)
    } else {
      await browser.alarms.create(outboxRetryAlarm, { when: nextAttemptAt })
    }
  }
}

/**
 * Uploads one capture. An image capture that carries bytes is first checked with
 * `/api/ingest/preflight`: when the server already stores that SHA-256, only the reference is
 * sent. The bytes stay in the outbox until the server accepts the capture, so if preflight fails
 * or the stored image disappears before upload (`409`), the full capture is sent instead.
 * Reports the byte size of whichever body produced the final response, so a `409` fallback counts
 * the full upload with zero saved bytes. Returns null if the pairing changed before upload.
 */
async function sendCapture(
  connection: DeviceConnection,
  delivery: OutboxDelivery,
): Promise<SentCapture | null> {
  const post = async (body: string) => {
    // Preflight and the hash-only attempt can each outlive a disconnect.
    if ((await loadConnection())?.pairingId !== connection.pairingId) {
      return null
    }
    return postToServer(connection.serverOrigin, captureRoutes[delivery.kind], {
      body,
      token: connection.token,
      timeoutMs: captureTimeoutMs,
    })
  }
  const referenceBody =
    delivery.kind === 'image' ? await buildStoredImageReference(connection, delivery.body) : null
  if (referenceBody !== null) {
    const result = await post(referenceBody)
    if (result === null) {
      return null
    }
    if (result.kind !== 'response' || result.status !== 409) {
      const bytesSent = utf8ByteLength(referenceBody)
      return {
        result,
        deduped: true,
        bytesSent,
        savedBytes: Math.max(0, delivery.byteSize - bytesSent),
      }
    }
  }
  const result = await post(delivery.body)
  return result === null
    ? null
    : { result, deduped: false, bytesSent: delivery.byteSize, savedBytes: 0 }
}

/**
 * Returns the image capture body without its bytes when preflight reports that the server
 * already stores an image with the same SHA-256, or null when the bytes should be sent.
 * Preflight is advisory: any failure or unexpected answer means the bytes are sent.
 */
async function buildStoredImageReference(
  connection: DeviceConnection,
  body: string,
): Promise<string | null> {
  let request: ImageCaptureRequest
  try {
    request = JSON.parse(body) as ImageCaptureRequest
  } catch {
    return null
  }
  const sha256 = request.sha256
  if (typeof sha256 !== 'string' || typeof request.bytes !== 'string') {
    return null
  }
  const preflight: PreflightRequest = { sha256Hashes: [sha256], canonicalUrls: [] }
  const result = await postToServer<PreflightResult>(connection.serverOrigin, preflightRoute, {
    body: JSON.stringify(preflight),
    token: connection.token,
    readBody: true,
    timeoutMs: preflightTimeoutMs,
  })
  if (result.kind !== 'response' || result.status !== 200 || result.body === null) {
    return null
  }
  await rememberVisualSnapshotSetting(connection, result.body.visualSnapshotsEnabled)
  const isStored =
    Array.isArray(result.body.images) &&
    result.body.images.some((image) => image?.sha256 === sha256 && image.present === true)
  return isStored ? JSON.stringify({ ...request, bytes: null }) : null
}

/** Maps a server answer to what the outbox should do with the capture. */
function classifyAttempt(result: ServerResult<unknown>): AttemptOutcome {
  if (result.kind === 'unreachable' || result.kind === 'redirected') {
    return { kind: 'retry', problem: result.kind, retryAfterSeconds: null }
  }
  const status = result.status
  if (status >= 200 && status < 300) {
    return { kind: 'delivered' }
  }
  switch (status) {
    case 400:
      return { kind: 'quarantine', reason: 'invalid' }
    case 409:
      return { kind: 'quarantine', reason: 'conflict' }
    case 413:
      return { kind: 'quarantine', reason: 'too-large' }
    case 415:
      return { kind: 'quarantine', reason: 'unsupported' }
    case 401:
      return { kind: 'credentials-rejected' }
  }
  const isBusy = status === 408 || status === 429 || status >= 500
  return {
    kind: 'retry',
    problem: isBusy ? 'busy' : 'refused',
    retryAfterSeconds: result.retryAfterSeconds,
  }
}

const validDeliveryProblems = new Set<string>(deliveryProblems)

/** Checks a stored delivery status record field by field. */
function isDeliveryStatus(value: unknown): value is DeliveryStatus {
  if (typeof value !== 'object' || value === null) {
    return false
  }
  const record = value as Record<string, unknown>
  return (
    typeof record.problem === 'string' &&
    validDeliveryProblems.has(record.problem) &&
    typeof record.failures === 'number' &&
    Number.isFinite(record.failures) &&
    record.failures >= 1 &&
    (record.nextAttemptAt === null ||
      (typeof record.nextAttemptAt === 'number' && Number.isFinite(record.nextAttemptAt)))
  )
}
