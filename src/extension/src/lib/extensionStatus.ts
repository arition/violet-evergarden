import type { PassiveCaptureSettings } from './passiveCapturePolicy'

/**
 * What the background shares with extension pages about the connection, the outbox and
 * passive capture settings. Nothing here carries a Device Token, a pairing proof, a captured
 * payload or server error text.
 */

/** Size limits for the IndexedDB outbox. */
export interface OutboxLimits {
  maxEntries: number
  /** Largest serialized capture, in UTF-8 bytes. */
  maxEntryBytes: number
  /** Total serialized bytes across every entry, including quarantined and held ones. */
  maxTotalBytes: number
}

/**
 * Why the server refused a capture for good: `invalid` (400), `conflict` (409),
 * `too-large` (413) or `unsupported` (415).
 */
export type QuarantineReason = 'invalid' | 'conflict' | 'too-large' | 'unsupported'

/** Outbox counts, without any captured content. */
export interface OutboxSummary {
  /** Captures waiting to be sent with the current pairing. */
  pending: number
  /** Captures the server refused, grouped by reason, for the current pairing. */
  quarantined: Array<{ reason: QuarantineReason; count: number }>
  /** Captures queued under another pairing or server, grouped by server origin. */
  held: Array<{ serverOrigin: string; count: number }>
  entryCount: number
  usedBytes: number
  limits: OutboxLimits
}

/**
 * Why delivery stopped: the server could not be reached, it redirected, it refused the
 * device's transport or route (403, 404 and other client errors), it was busy (408, 429 or a
 * server error), or the browser no longer grants the extension access to the server origin.
 */
export const deliveryProblems = [
  'unreachable',
  'redirected',
  'refused',
  'busy',
  'permission-missing',
] as const

export type DeliveryProblem = (typeof deliveryProblems)[number]

/** Delivery is waiting after a failure. `nextAttemptAt` is null when only the owner can fix it. */
export interface DeliveryStatus {
  problem: DeliveryProblem
  failures: number
  nextAttemptAt: number | null
}

/** The paired server, shown in settings and the popup. */
export interface ConnectionView {
  serverOrigin: string
  deviceName: string
  connectedAt: number
}

/** A pairing request the owner still needs to approve in the web workspace. */
export interface PairingView {
  serverOrigin: string
  deviceName: string
  /** Short-lived code the owner approves. The separate exchange proof stays in the background. */
  approvalCode: string
  expiresAt: number
}

/** The server refused the stored Device Token, so the owner needs to pair again. */
export interface ConnectionIssueView {
  kind: 'credentials-rejected'
  serverOrigin: string
  at: number
}

/** Everything settings and the popup show. */
export interface ExtensionStatus {
  connection: ConnectionView | null
  issue: ConnectionIssueView | null
  pairing: PairingView | null
  outbox: OutboxSummary
  delivery: DeliveryStatus | null
  /** The owner's pause switch and domain rules for passive capture. */
  passiveCapture: PassiveCaptureSettings
  /**
   * Whether the browser grants the optional access to websites that passive capture needs. It
   * is the browser's grant, separate from the owner's pause switch.
   */
  websiteAccess: boolean
}
