import { browser } from 'wxt/browser'
import { preflightRoute } from '@/lib/captureContract'
import type { PreflightResult } from '@/lib/captureContract'
import type { PairingView } from '@/lib/extensionStatus'
import type { ServerOrigin } from '@/lib/serverOrigin'
import { isDeviceToken, readDeviceName } from '@/lib/pairingInput'
import { saveConnection } from './deviceConnection'
import type { DeviceConnection } from './deviceConnection'
import { postToServer } from './serverApi'

/** Alarm that keeps polling for approval if settings closes while a pairing is pending. */
export const pairingPollAlarm = 'violet-pairing-poll'

/**
 * A pairing request waiting for the owner's approval. It lives in `browser.storage.session`,
 * which stays in memory, so the requester proof is never written to disk.
 */
interface PendingPairing extends PairingView {
  requesterProof: string
  /** Earliest time for the next exchange attempt. */
  nextPollAt: number
}

/** Why a pairing or manual token step did not succeed. */
export type PairingProblem =
  | 'invalid-name'
  | 'invalid-token'
  | 'unreachable'
  | 'redirected'
  | 'refused'
  | 'not-found'
  | 'busy'
  | 'token-rejected'
  | 'expired'

/** Result of starting a pairing or saving a manual token. */
export type PairingStepResult =
  | { ok: true; connection?: DeviceConnection }
  | { ok: false; problem: PairingProblem; retryAfterSeconds: number | null }

/** Result of one approval check. */
export type PairingPollResult =
  | { state: 'none' | 'waiting' | 'expired' | 'redirected' }
  | { state: 'paired'; connection: DeviceConnection }

/**
 * Each run shares one poll. Replacing the run invalidates late replies, including a waiting
 * reply that would otherwise put a cancelled proof back into storage.
 */
interface PairingRun {
  poll: Promise<PairingPollResult> | null
}

let pairingRun: PairingRun = { poll: null }

const pendingPairingKey = 'violet:pendingPairing'
const pairingTimeoutMs = 15_000
/** The backend asks extensions to poll the exchange no more than once every five seconds. */
const pollIntervalMs = 5_000
const pairingCodePattern = /^[A-Za-z0-9_-]{43}$/

/** Reads the pending pairing, if any, without the requester proof. */
export async function loadPairingView(): Promise<PairingView | null> {
  const pending = await loadPendingPairing()
  if (pending === null) {
    return null
  }
  const { serverOrigin, deviceName, approvalCode, expiresAt } = pending
  return { serverOrigin, deviceName, approvalCode, expiresAt }
}

/** Builds the web workspace link that shows the approval code. The fragment never reaches the server. */
export function approvalPageUrl(pairing: PairingView): string {
  return `${pairing.serverOrigin}/pair#code=${encodeURIComponent(pairing.approvalCode)}`
}

/**
 * Asks the server for a new pairing and opens the approval page in a new tab.
 *
 * The server returns an approval code for the owner and a separate requester proof for the
 * extension. Only the approval code goes into the tab's URL.
 */
export async function startPairing(
  run: PairingRun,
  server: ServerOrigin,
  deviceNameInput: string,
  now: number,
): Promise<PairingStepResult> {
  const deviceName = readDeviceName(deviceNameInput)
  if (deviceName === null) {
    return { ok: false, problem: 'invalid-name', retryAfterSeconds: null }
  }
  if (run !== pairingRun) {
    return { ok: false, problem: 'expired', retryAfterSeconds: null }
  }
  const result = await postToServer<unknown>(server.origin, '/api/auth/devices/pair-request', {
    body: JSON.stringify({ name: deviceName }),
    readBody: true,
    timeoutMs: pairingTimeoutMs,
  })
  if (result.kind !== 'response') {
    return { ok: false, problem: result.kind, retryAfterSeconds: null }
  }
  if (result.status !== 200) {
    return {
      ok: false,
      problem: describeStatus(result.status),
      retryAfterSeconds: result.retryAfterSeconds,
    }
  }
  if (run !== pairingRun) {
    return { ok: false, problem: 'expired', retryAfterSeconds: null }
  }
  const challenge = readChallenge(result.body)
  if (challenge === null) {
    return { ok: false, problem: 'refused', retryAfterSeconds: null }
  }
  const pending: PendingPairing = {
    serverOrigin: server.origin,
    deviceName,
    approvalCode: challenge.approvalCode,
    requesterProof: challenge.requesterProof,
    expiresAt: challenge.expiresAt,
    nextPollAt: now + pollIntervalMs,
  }
  // Chrome fires alarms at most every 30 seconds; settings polls faster while it is open.
  await Promise.all([
    browser.storage.session.set({ [pendingPairingKey]: pending }),
    browser.alarms.create(pairingPollAlarm, { periodInMinutes: 0.5 }),
  ])
  if (run !== pairingRun) {
    return { ok: false, problem: 'expired', retryAfterSeconds: null }
  }
  await browser.tabs.create({ url: approvalPageUrl(pending) })
  return { ok: true }
}

/**
 * Checks once whether the owner approved the pending pairing, and stores the Device Token when
 * they have. Overlapping calls share one request, because the server hands out the token only
 * once and treats a second exchange with a used proof as expired.
 */
export function pollPairing(
  now: number,
  createPairingId: () => string,
): Promise<PairingPollResult> {
  const run = pairingRun
  run.poll ??= exchangeOnce(now, createPairingId).finally(() => {
    run.poll = null
  })
  return run.poll
}

/** Invalidates outstanding requests before clearing the proof and its alarm. */
export async function cancelPairing() {
  const run: PairingRun = { poll: null }
  pairingRun = run
  await Promise.all([
    browser.storage.session.remove(pendingPairingKey),
    browser.alarms.clear(pairingPollAlarm),
  ])
  return run
}

/**
 * Checks a manually issued token against the server before storing it. The check is an empty
 * preflight, which sends no capture data and only needs the `capture` scope.
 */
export async function saveManualToken(
  run: PairingRun,
  server: ServerOrigin,
  deviceNameInput: string,
  token: string,
  now: number,
  pairingId: string,
): Promise<PairingStepResult> {
  const deviceName = readDeviceName(deviceNameInput)
  if (deviceName === null) {
    return { ok: false, problem: 'invalid-name', retryAfterSeconds: null }
  }
  const trimmedToken = token.trim()
  if (!isDeviceToken(trimmedToken)) {
    return { ok: false, problem: 'invalid-token', retryAfterSeconds: null }
  }
  if (run !== pairingRun) {
    return { ok: false, problem: 'expired', retryAfterSeconds: null }
  }
  const result = await postToServer<PreflightResult>(server.origin, preflightRoute, {
    readBody: true,
    body: '{}',
    token: trimmedToken,
    timeoutMs: pairingTimeoutMs,
  })
  if (result.kind !== 'response') {
    return { ok: false, problem: result.kind, retryAfterSeconds: null }
  }
  if (result.status === 401) {
    return { ok: false, problem: 'token-rejected', retryAfterSeconds: null }
  }
  if (result.status !== 200) {
    return {
      ok: false,
      problem: describeStatus(result.status),
      retryAfterSeconds: result.retryAfterSeconds,
    }
  }
  const connection: DeviceConnection = {
    serverOrigin: server.origin,
    pairingId,
    deviceName,
    deviceId: null,
    token: trimmedToken,
    connectedAt: now,
  }
  if (run !== pairingRun) {
    return { ok: false, problem: 'expired', retryAfterSeconds: null }
  }
  await saveConnection(connection, result.body?.visualSnapshotsEnabled)
  return { ok: true, connection }
}

/** One approval check against `pair-exchange`, with the poll pacing and expiry rules applied. */
async function exchangeOnce(
  now: number,
  createPairingId: () => string,
): Promise<PairingPollResult> {
  const run = pairingRun
  const pending = await loadPendingPairing()
  if (run !== pairingRun) {
    return { state: 'none' }
  }
  if (pending === null) {
    // Session storage is cleared on browser restart, but the poll alarm can outlive it.
    await browser.alarms.clear(pairingPollAlarm)
    return { state: 'none' }
  }
  if (pending.expiresAt <= now) {
    await cancelPairing()
    return { state: 'expired' }
  }
  if (pending.nextPollAt > now) {
    return { state: 'waiting' }
  }
  const result = await postToServer<unknown>(
    pending.serverOrigin,
    '/api/auth/devices/pair-exchange',
    {
      body: JSON.stringify({ requesterProof: pending.requesterProof }),
      readBody: true,
      timeoutMs: pairingTimeoutMs,
    },
  )
  if (run !== pairingRun) {
    return { state: 'none' }
  }
  if (result.kind === 'redirected') {
    await cancelPairing()
    return { state: 'redirected' }
  }
  if (result.kind === 'response' && result.status === 200) {
    const grant = readGrant(result.body)
    if (grant !== null) {
      const connection: DeviceConnection = {
        serverOrigin: pending.serverOrigin,
        pairingId: createPairingId(),
        deviceName: grant.deviceName,
        deviceId: grant.deviceId,
        token: grant.token,
        connectedAt: now,
      }
      const completed = await cancelPairing()
      if (completed !== pairingRun) {
        return { state: 'none' }
      }
      await saveConnection(connection)
      return { state: 'paired', connection }
    }
  }
  if (result.kind === 'response' && (result.status === 401 || result.status === 200)) {
    // The proof expired, was already used, or the grant was malformed; start over.
    await cancelPairing()
    return { state: 'expired' }
  }
  const delayMs =
    result.kind === 'response' && result.retryAfterSeconds !== null
      ? Math.max(pollIntervalMs, result.retryAfterSeconds * 1000)
      : pollIntervalMs
  await browser.storage.session.set({
    [pendingPairingKey]: { ...pending, nextPollAt: now + delayMs },
  })
  return { state: 'waiting' }
}

/** Reads the pending pairing from session storage, ignoring a record of the wrong shape. */
async function loadPendingPairing(): Promise<PendingPairing | null> {
  const stored: unknown = (await browser.storage.session.get(pendingPairingKey))[pendingPairingKey]
  if (typeof stored !== 'object' || stored === null) {
    return null
  }
  const record = stored as Record<string, unknown>
  return typeof record.serverOrigin === 'string' &&
    typeof record.deviceName === 'string' &&
    typeof record.approvalCode === 'string' &&
    typeof record.requesterProof === 'string' &&
    typeof record.expiresAt === 'number' &&
    typeof record.nextPollAt === 'number'
    ? (record as unknown as PendingPairing)
    : null
}

/** Maps a non-success status from a pairing or token check to a problem settings can explain. */
function describeStatus(status: number): PairingProblem {
  if (status === 404) {
    return 'not-found'
  }
  if (status === 408 || status === 429 || status >= 500) {
    return 'busy'
  }
  return 'refused'
}

/** Reads a `pair-request` answer, accepting only codes in the backend's exact format. */
function readChallenge(
  body: unknown,
): { approvalCode: string; requesterProof: string; expiresAt: number } | null {
  if (typeof body !== 'object' || body === null) {
    return null
  }
  const record = body as Record<string, unknown>
  const expiresAt = typeof record.expiresAt === 'string' ? Date.parse(record.expiresAt) : Number.NaN
  return typeof record.approvalCode === 'string' &&
    pairingCodePattern.test(record.approvalCode) &&
    typeof record.requesterProof === 'string' &&
    pairingCodePattern.test(record.requesterProof) &&
    Number.isFinite(expiresAt)
    ? { approvalCode: record.approvalCode, requesterProof: record.requesterProof, expiresAt }
    : null
}

/** Reads a successful `pair-exchange` answer: the device ID and name, and the token. */
function readGrant(body: unknown): { token: string; deviceId: string; deviceName: string } | null {
  if (typeof body !== 'object' || body === null) {
    return null
  }
  const record = body as Record<string, unknown>
  const device = record.device
  if (typeof device !== 'object' || device === null || typeof record.token !== 'string') {
    return null
  }
  const deviceRecord = device as Record<string, unknown>
  return isDeviceToken(record.token) &&
    typeof deviceRecord.id === 'string' &&
    typeof deviceRecord.name === 'string'
    ? { token: record.token, deviceId: deviceRecord.id, deviceName: deviceRecord.name }
    : null
}
