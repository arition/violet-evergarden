import { browser } from 'wxt/browser'
import type { CurrentTabStatus, ExtensionStatus } from './extensionStatus'
import { domainRuleModes, isValidPassiveCaptureThresholds } from './passiveCapturePolicy'
import type { DomainRuleMode, PassiveCaptureThresholds } from './passiveCapturePolicy'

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
  | { type: 'passive/set-thresholds'; thresholds: PassiveCaptureThresholds }
  | { type: 'tab/status'; tabId: number }
  | { type: 'metrics/reset' }

/**
 * Why a request did not do what was asked. Pairing problems come from the server's answer;
 * `invalid-server`, `invalid-name`, `invalid-token`, `invalid-domain` and `invalid-thresholds`
 * come from checking the owner's input, `too-many-rules` means the domain rule list is full, and
 * `permission-missing` means the browser has not granted access to the server origin.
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
  | 'invalid-thresholds'

/** The background's answer: fresh status plus the problem, if the request failed. */
export interface BackgroundReply {
  status: ExtensionStatus
  problem: BackgroundProblem | null
  /** Seconds the server asked the extension to wait, when it was throttled. */
  retryAfterSeconds: number | null
  /** Passive capture status of the requested tab. Present on `tab/status` replies. */
  tabStatus?: CurrentTabStatus | null
}

/** Checks the shape of a runtime message before the background acts on it. */
export function isBackgroundRequest(message: unknown): message is BackgroundRequest {
  if (typeof message !== 'object' || message === null) {
    return false
  }
  const record = message as Record<string, unknown>
  const type = record.type as BackgroundRequest['type']
  switch (type) {
    case 'status':
    case 'pairing/poll':
    case 'pairing/open-approval':
    case 'pairing/cancel':
    case 'disconnect':
    case 'outbox/deliver':
    case 'outbox/discard-quarantined':
    case 'metrics/reset':
      return true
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
    case 'passive/set-thresholds':
      return isValidPassiveCaptureThresholds(record.thresholds)
    case 'tab/status':
      // Browser tab IDs are non-negative safe integers.
      return (
        typeof record.tabId === 'number' && Number.isSafeInteger(record.tabId) && record.tabId >= 0
      )
    default:
      return isUnhandledRequestType(type)
  }
}

/** Rejects unknown runtime message types while checking at compile time that every variant is handled. */
function isUnhandledRequestType(_type: never): false {
  return false
}

/** Sends a request to the background and waits for its reply. */
export async function requestBackground(request: BackgroundRequest): Promise<BackgroundReply> {
  const reply = (await browser.runtime.sendMessage(request)) as BackgroundReply | null | undefined
  if (reply === null || reply === undefined) {
    throw new Error('The extension background did not answer.')
  }
  return reply
}

/**
 * Asks the background for a tab's passive capture status. Returns null when the tab cannot be
 * read, for example after it closed.
 */
export async function requestTabStatus(tabId: number): Promise<CurrentTabStatus | null> {
  const reply = await requestBackground({ type: 'tab/status', tabId })
  return reply.tabStatus ?? null
}
