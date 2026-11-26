import type { BackgroundProblem } from './backgroundMessages'
import type { DeliveryStatus, QuarantineReason } from './extensionStatus'
import { maxDomainRules } from './passiveCapturePolicy'
import type { VaultSaveProblem } from './vaultCapture'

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
      return 'Pair this browser with your server in settings first.'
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
      return 'The capture conflicted with what the server already has'
    case 'too-large':
      return 'The capture was too large for the server'
    case 'unsupported':
      return 'The server doesn’t accept the capture’s format'
  }
}

const sizeFormat = new Intl.NumberFormat(undefined, {
  style: 'unit',
  unit: 'megabyte',
  maximumFractionDigits: 1,
})

/** Formats a byte count in binary megabytes, the unit the outbox limits use. */
export function formatSize(bytes: number): string {
  return sizeFormat.format(bytes / (1024 * 1024))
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
