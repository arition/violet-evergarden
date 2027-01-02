import type { BackgroundProblem } from './backgroundMessages'
import { isOutboxFull, localDayKey, quarantineReasons } from './extensionStatus'
import type {
  DeliveryStatus,
  ExtensionStatus,
  PassiveTabOffReason,
  QuarantineReason,
  RecentActivityItem,
} from './extensionStatus'
import { maxDomainRules } from './passiveCapturePolicy'
import type { DomainRuleMode } from './passiveCapturePolicy'
import type { VaultSaveProblem } from './vaultCapture'

/**
 * User-facing status copy, sync health derivation, and byte and timestamp formatters shared by
 * extension surfaces.
 */

/** Explains why a settings action failed, in words the owner can act on. */
export function describeProblem(
  problem: BackgroundProblem,
  retryAfterSeconds: number | null,
): string {
  switch (problem) {
    case 'invalid-server':
      return 'Enter a server address such as https://violet.example.net.'
    case 'permission-missing':
      return 'The browser didn’t allow access to this server. Allow access when asked to continue.'
    case 'invalid-name':
      return 'Enter a device name of up to 128 characters.'
    case 'invalid-token':
      return 'Paste the whole token. It starts with ve_pat_ and has 50 characters.'
    case 'unreachable':
      return 'The server can’t be reached. Check the address and your connection.'
    case 'redirected':
      return 'The server answered with a redirect, which the extension doesn’t follow. Enter the exact address Violet is configured with.'
    case 'refused':
      return 'The server refused the request. Check that this is Violet’s configured HTTPS address.'
    case 'not-found':
      return 'This server doesn’t offer device pairing. Check the address and that owner sign-in is set up.'
    case 'busy':
      return retryAfterSeconds === null
        ? 'The server is busy. Try again shortly.'
        : `The server is busy. Try again in ${retryAfterSeconds} seconds.`
    case 'token-rejected':
      return 'The server didn’t accept this token. Check it, or create a new one in Violet’s settings.'
    case 'expired':
      return 'The pairing request expired or was already used. Start pairing again.'
    case 'not-connected':
      return 'Connect to a server first.'
    case 'invalid-domain':
      return 'Enter a domain such as example.com, or an IP address.'
    case 'too-many-rules':
      return `You can keep up to ${maxDomainRules} domain rules. Remove one to add another.`
    case 'invalid-thresholds':
      return 'One of the capture timing or image values is outside its allowed range. Check the values and save again.'
  }
}

/** Explains why queued captures are not being sent. */
export function describeDelivery(delivery: DeliveryStatus): string {
  switch (delivery.problem) {
    case 'unreachable':
      return 'The server can’t be reached. Captures stay in this browser until it responds.'
    case 'redirected':
      return 'The server answered with a redirect, so nothing was sent. Check the server’s address settings.'
    case 'refused':
      return 'The server refused uploads from this device. Check that it is set up for HTTPS at this address.'
    case 'busy':
      return 'The server is busy. Captures stay in this browser until it can take them.'
    case 'permission-missing':
      return 'The browser no longer lets the extension reach this server. Allow access to resume.'
  }
}

/** Explains why an explicit Vault save did not reach the outbox. */
export function describeVaultProblem(problem: VaultSaveProblem): string {
  switch (problem) {
    case 'not-connected':
      return 'Check the server connection in settings, then try saving again.'
    case 'private-tab':
      return 'Pages in private windows aren’t saved.'
    case 'unsupported-page':
      return 'Only web pages (http and https) can be saved.'
    case 'violet-page':
      return 'Violet’s own pages aren’t saved to Vault.'
    case 'page-changed':
      return 'The page changed or closed while saving. Try again.'
    case 'page-unavailable':
      return 'The browser didn’t let the extension read this page.'
    case 'page-too-large':
      return 'The page is too large to archive as a single file.'
    case 'screenshot-unavailable':
      return 'Screenshots are turned on in Violet, but the browser couldn’t capture this page. Try again, or turn screenshots off in Violet’s settings.'
    case 'screenshot-too-large':
      return 'Screenshots are turned on in Violet, but this page is too large to capture whole. Turn screenshots off in Violet’s settings to save it.'
    case 'image-unreadable':
      return 'The site doesn’t let extensions read this image.'
    case 'image-unsupported':
      return 'Only JPEG, PNG, WebP and GIF images up to 16 MB can be saved.'
    case 'outbox-full':
      return 'The outbox is full. Send or discard queued captures in settings.'
    case 'capture-too-large':
      return 'This capture is too large to queue.'
  }
}

/** Names the reason the server refused a capture, for the quarantine list. */
export function describeQuarantine(reason: QuarantineReason): string {
  switch (reason) {
    case 'invalid':
      return 'The server found the capture invalid'
    case 'conflict':
      return 'The server reported a conflict'
    case 'too-large':
      return 'The capture was too large for the server'
    case 'unsupported':
      return 'The server doesn’t accept the capture’s format'
  }
}

/** Names each domain rule mode and what it captures, for rule pickers in settings and the popup. */
export const domainRuleModeLabels: Record<DomainRuleMode, string> = {
  'always-stream': 'Always Stream: pages and images',
  'pages-only': 'Pages Only: pages, no images',
  block: 'Block Domain: nothing',
}

/** Explains why passive capture is off in the current tab. */
export function describePassiveOffReason(reason: PassiveTabOffReason): string {
  switch (reason) {
    case 'not-paired':
      return 'Connect to a Violet server to start passive capture.'
    case 'website-access-missing':
      return 'Passive capture needs access to websites. Allow it to start capturing.'
    case 'private-tab':
      return 'Pages in private windows aren’t captured.'
    case 'unsupported-url':
      return 'Only web pages (http and https) are captured.'
    case 'paused':
      return 'Passive capture is paused.'
    case 'local-network':
      return 'Pages on your local network aren’t captured.'
    case 'violet-server':
      return 'Violet’s own pages aren’t captured.'
    case 'sign-in':
      return 'Sign-in and account pages aren’t captured.'
    case 'webmail':
      return 'Webmail pages aren’t captured.'
    case 'banking':
      return 'Banking and payment pages aren’t captured.'
    case 'blocked-domain':
      return 'A Block Domain rule covers this site.'
    case 'settings-unavailable':
      return 'The passive capture settings couldn’t be read, so capture stays off.'
  }
}

/**
 * The state of syncing with the server, as the popup's health pill shows it:
 * - `not-connected`, `awaiting-approval`, `token-rejected`: no usable pairing yet.
 * - `syncing`: captures are being sent or are waiting for the next send.
 * - `retrying`: a send failed and will run again on its own.
 * - `offline`: the server can't be reached; sending resumes when it answers.
 * - `attention`: the owner has to act, because delivery stopped, the server refused
 *   captures, or the outbox is full.
 * - `synced`: everything queued has reached the server.
 */
export type SyncHealth =
  | 'synced'
  | 'syncing'
  | 'retrying'
  | 'offline'
  | 'attention'
  | 'awaiting-approval'
  | 'token-rejected'
  | 'not-connected'

/** Derives the sync health state from the current extension status. */
export function syncHealthOf(status: ExtensionStatus): SyncHealth {
  if (status.connection === null) {
    if (status.pairing !== null) {
      return 'awaiting-approval'
    }
    return status.issue === null ? 'not-connected' : 'token-rejected'
  }
  if (status.syncing) {
    return 'syncing'
  }
  if (status.delivery !== null) {
    // No retry time means the courier gave up until the owner fixes something.
    if (status.delivery.nextAttemptAt === null) {
      return 'attention'
    }
    return status.delivery.problem === 'unreachable' ? 'offline' : 'retrying'
  }
  if (status.outbox.quarantined.some((group) => group.count > 0) || isOutboxFull(status.outbox)) {
    return 'attention'
  }
  return status.outbox.pending > 0 ? 'syncing' : 'synced'
}

/** Short label for a sync health state. */
export function describeSyncHealth(health: SyncHealth): string {
  switch (health) {
    case 'synced':
      return 'Synced'
    case 'syncing':
      return 'Syncing'
    case 'retrying':
      return 'Retrying'
    case 'offline':
      return 'Offline'
    case 'attention':
      return 'Attention'
    case 'awaiting-approval':
      return 'Waiting for approval'
    case 'token-rejected':
      return 'Token rejected'
    case 'not-connected':
      return 'Not connected'
  }
}

/** Says where a capture in the recent activity log ended up, with the reason when it failed. */
export function describeActivityOutcome(
  item: Pick<RecentActivityItem, 'outcome' | 'reason'>,
): string {
  switch (item.outcome) {
    case 'queued':
      return 'Waiting to send'
    case 'delivered':
      return 'Sent'
    case 'deduped':
      return 'Sent, image already on the server'
    case 'quarantined':
      return isQuarantineReason(item.reason)
        ? describeQuarantine(item.reason)
        : 'The server refused the capture'
    case 'dropped':
      if (item.reason === 'outbox-full') {
        return 'Not saved because the outbox was full'
      }
      if (item.reason === 'too-large') {
        return 'Not saved because it was too large to queue'
      }
      return 'Not saved'
  }
}

/** Narrows an activity reason to one of the server's quarantine reasons. */
function isQuarantineReason(reason: RecentActivityItem['reason']): reason is QuarantineReason {
  return reason !== null && (quarantineReasons as readonly string[]).includes(reason)
}

const kibibyte = 1024
const mebibyte = kibibyte * 1024

const sizeFormat = new Intl.NumberFormat(undefined, {
  style: 'unit',
  unit: 'megabyte',
  maximumFractionDigits: 1,
})

/** Formats a byte count in binary megabytes, the unit the outbox limits use. */
export function formatSize(bytes: number): string {
  return sizeFormat.format(bytes / mebibyte)
}

const byteCountFormat = new Intl.NumberFormat(undefined, { maximumFractionDigits: 1 })

/**
 * Formats a byte count compactly in binary units (`B`, `KB`, or `MB`), such as `512 B`,
 * `1.5 KB` or `2.3 MB`, for capture sizes and metric byte totals.
 */
export function formatBytes(bytes: number): string {
  if (bytes < kibibyte) {
    return `${byteCountFormat.format(bytes)} B`
  }
  if (bytes < mebibyte) {
    return `${byteCountFormat.format(bytes / kibibyte)} KB`
  }
  return `${byteCountFormat.format(bytes / mebibyte)} MB`
}

/** Formats a count of captures with singular or plural noun. */
export function formatCaptureCount(count: number): string {
  return count === 1 ? '1 capture' : `${count} captures`
}

const timeFormat = new Intl.DateTimeFormat(undefined, { timeStyle: 'short' })
const dateTimeFormat = new Intl.DateTimeFormat(undefined, {
  dateStyle: 'medium',
  timeStyle: 'short',
})

/** Formats a time later today, such as a retry or pairing expiry. */
export function formatTime(timestamp: number): string {
  return timeFormat.format(timestamp)
}

/** Formats a date and time, such as when the extension was connected. */
export function formatDateTime(timestamp: number): string {
  return dateTimeFormat.format(timestamp)
}

const minuteMs = 60 * 1000
const hourMs = 60 * minuteMs
const dayMs = 24 * hourMs

/**
 * Formats how long ago something happened: `just now` under a minute, then `5m ago` and
 * `3h ago`, then the date and time from a day on. Times slightly in the future, from clock
 * drift, read as `just now`.
 */
export function formatRelativeTime(timestamp: number, now: number): string {
  const elapsedMs = now - timestamp
  if (elapsedMs < minuteMs) {
    return 'just now'
  }
  if (elapsedMs < hourMs) {
    return `${Math.floor(elapsedMs / minuteMs)}m ago`
  }
  if (elapsedMs < dayMs) {
    return `${Math.floor(elapsedMs / hourMs)}h ago`
  }
  return formatDateTime(timestamp)
}

/** Formats a timestamp as a clock time when it falls on today's local date, else with the date. */
export function formatShortTimestamp(timestamp: number, now: number): string {
  return localDayKey(timestamp) === localDayKey(now)
    ? formatTime(timestamp)
    : formatDateTime(timestamp)
}
