import { browser } from 'wxt/browser'
import { captureRoutes } from '@/lib/captureContract'
import { deliveryProblems } from '@/lib/extensionStatus'
import type { DeliveryProblem, DeliveryStatus, QuarantineReason } from '@/lib/extensionStatus'
import { parseServerOrigin } from '@/lib/serverOrigin'
import type { CaptureOutbox } from './captureOutbox'
import { loadConnection, rejectConnection } from './deviceConnection'
import { postToServer } from './serverApi'
import type { ServerResult } from './serverApi'

/** Alarm that wakes the background to retry delivery after a failure. */
export const outboxRetryAlarm = 'violet-outbox-retry'

const deliveryStatusKey = 'violet:outboxDelivery'
const captureTimeoutMs = 30_000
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
   * retry alarm fires or the owner presses retry.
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
      // Keep waiting for the scheduled retry, and recreate its alarm if the browser dropped it.
      if (
        status.nextAttemptAt !== null &&
        (await browser.alarms.get(outboxRetryAlarm)) === undefined
      ) {
        await browser.alarms.create(outboxRetryAlarm, { when: status.nextAttemptAt })
      }
      return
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

    const binding = { serverOrigin: connection.serverOrigin, pairingId: connection.pairingId }
    // Backoff grows only across consecutive failures; a delivered capture starts it over.
    let previous = status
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
      const result = await postToServer(connection.serverOrigin, captureRoutes[delivery.kind], {
        body: delivery.body,
        token: connection.token,
        timeoutMs: captureTimeoutMs,
      })
      const outcome = classifyAttempt(result)
      switch (outcome.kind) {
        case 'delivered':
          await this.outbox.remove(delivery.seq)
          previous = null
          break
        case 'quarantine':
          await this.outbox.quarantine(delivery.seq, outcome.reason)
          break
        case 'credentials-rejected':
          if ((await loadConnection())?.pairingId === connection.pairingId) {
            await rejectConnection(connection, this.now())
          }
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
