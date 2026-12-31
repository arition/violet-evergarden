import { browser } from 'wxt/browser'
import type { ExtensionStatus } from './extensionStatus'
import { domainRuleModes } from './passiveCapturePolicy'
import type { DomainRuleMode } from './passiveCapturePolicy'

/**
 * Requests that extension pages send to the background. The background owns the Device Token,
 * the pairing proof and the outbox, so pages only ask it to act and read back redacted status.
 */
export type BackgroundRequest =
  | { type: 'status' }
  | { type: 'pairing/start'; serverUrl: string; deviceName: string }
  | { type: 'pairing/poll' }
  | { type: 'pairing/open-approval' }
  | { type: 'pairing/cancel' }
  | { type: 'token/save'; serverUrl: string; deviceName: string; token: string }
  | { type: 'disconnect' }
  | { type: 'outbox/deliver' }
  | { type: 'outbox/retry-conflicts'; serverOrigin: string }
  | { type: 'outbox/adopt-held'; serverOrigin: string }
  | { type: 'outbox/discard-held'; serverOrigin: string }
  | { type: 'outbox/discard-quarantined' }
  | { type: 'passive/set-paused'; paused: boolean }
  | { type: 'passive/set-rule'; domain: string; mode: DomainRuleMode }
  | { type: 'passive/remove-rule'; domain: string }

/**
 * Why a request did not do what was asked. Pairing problems come from the server's answer;
 * `invalid-server`, `invalid-name`, `invalid-token` and `invalid-domain` come from checking the
 * owner's input, `too-many-rules` means the domain rule list is full, and `permission-missing`
 * means the browser has not granted access to the server origin.
 */
export type BackgroundProblem =
  | 'invalid-server'
  | 'permission-missing'
  | 'invalid-name'
  | 'invalid-token'
  | 'unreachable'
  | 'redirected'
  | 'refused'
  | 'not-found'
  | 'busy'
  | 'token-rejected'
  | 'expired'
  | 'not-connected'
  | 'invalid-domain'
  | 'too-many-rules'

/** The background's answer: fresh status plus the problem, if the request failed. */
export interface BackgroundReply {
  status: ExtensionStatus
  problem: BackgroundProblem | null
  /** Seconds the server asked the extension to wait, when it was throttled. */
  retryAfterSeconds: number | null
}

const requestTypes = new Set<BackgroundRequest['type']>([
  'status',
  'pairing/start',
  'pairing/poll',
  'pairing/open-approval',
  'pairing/cancel',
  'token/save',
  'disconnect',
  'outbox/deliver',
  'outbox/retry-conflicts',
  'outbox/adopt-held',
  'outbox/discard-held',
  'outbox/discard-quarantined',
  'passive/set-paused',
  'passive/set-rule',
  'passive/remove-rule',
])

/** Checks the shape of a runtime message before the background acts on it. */
export function isBackgroundRequest(message: unknown): message is BackgroundRequest {
  if (typeof message !== 'object' || message === null || !('type' in message)) {
    return false
  }
  const record = message as Record<string, unknown>
  if (!requestTypes.has(record.type as BackgroundRequest['type'])) {
    return false
  }
  switch (record.type) {
    case 'pairing/start':
      return typeof record.serverUrl === 'string' && typeof record.deviceName === 'string'
    case 'token/save':
      return (
        typeof record.serverUrl === 'string' &&
        typeof record.deviceName === 'string' &&
        typeof record.token === 'string'
      )
    case 'outbox/retry-conflicts':
    case 'outbox/adopt-held':
    case 'outbox/discard-held':
      return typeof record.serverOrigin === 'string'
    case 'passive/set-paused':
      return typeof record.paused === 'boolean'
    case 'passive/set-rule':
      return (
        typeof record.domain === 'string' && domainRuleModes.includes(record.mode as DomainRuleMode)
      )
    case 'passive/remove-rule':
      return typeof record.domain === 'string'
    default:
      return true
  }
}

/** Sends a request to the background and waits for its reply. */
export async function requestBackground(request: BackgroundRequest): Promise<BackgroundReply> {
  const reply = (await browser.runtime.sendMessage(request)) as BackgroundReply | null | undefined
  if (reply === null || reply === undefined) {
    throw new Error('The extension background did not answer.')
  }
  return reply
}
