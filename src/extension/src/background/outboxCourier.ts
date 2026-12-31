import { browser } from 'wxt/browser'
import { captureRoutes, preflightRoute } from '@/lib/captureContract'
import type { ImageCaptureRequest, PreflightRequest, PreflightResult } from '@/lib/captureContract'
import { deliveryProblems } from '@/lib/extensionStatus'
import type { DeliveryProblem, DeliveryStatus, QuarantineReason } from '@/lib/extensionStatus'
import { parseServerOrigin } from '@/lib/serverOrigin'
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

/** Wakes the background after a failure or an interrupted upload. */
export const outboxRetryAlarm = 'violet-outbox-retry'

const deliveryStatusKey = 'violet:outboxDelivery'
const captureTimeoutMs = 30_000
const preflightTimeoutMs = 10_000
/** Chrome does not fire alarms sooner than 30 seconds after they are set. */
const minRetryDelayMs = 30_000
const maxRetryDelayMs = 30 * 60_000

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
  private running: Promise<void> | null = null
  private shouldRunAgain = false
  private shouldForceAgain = false

  constructor(
    outbox: CaptureOutbox,
    now: () => number = Date.now,
    random: () => number = Math.random,
  ) {
    this.outbox = outbox
    this.now = now
    this.random = random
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
    this.running = (async () => {
      try {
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
      }
    })()
    return this.running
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
      const result = await sendCapture(connection, delivery)
      if (result === null) {
        return
      }
      const outcome = classifyAttempt(result)
      // Keep acknowledgements, but don't apply an old server's refusal or retry delay to a new pairing.
      if (
        outcome.kind !== 'delivered' &&
        (await loadConnection())?.pairingId !== connection.pairingId
      ) {
        return
      }
      switch (outcome.kind) {
        case 'delivered':
          await this.outbox.remove(delivery.seq)
          previous = null
          break
        case 'quarantine':
          await this.outbox.quarantine(delivery.seq, outcome.reason)
          break
        case 'credentials-rejected':
          await rejectConnection(connection, this.now())
          await clearDeliveryStatus()
          return
        case 'retry':
          await this.recordFailure(previous, outcome.problem, outcome.retryAfterSeconds, true)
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
  ) {
    const failures = (previous?.failures ?? 0) + 1
    const delay = Math.max(retryDelayMs(failures, this.random), (retryAfterSeconds ?? 0) * 1000)
    const nextAttemptAt = shouldRetry ? this.now() + delay : null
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
 * or the stored image disappears before the upload (`409`), the full capture is sent instead.
 * Returns null when the owner changed pairings before the upload.
 */
async function sendCapture(
  connection: DeviceConnection,
  delivery: OutboxDelivery,
): Promise<ServerResult<unknown> | null> {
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
    if (result?.kind !== 'response' || result.status !== 409) {
      return result
    }
  }
  return post(delivery.body)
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
