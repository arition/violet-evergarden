import type { CaptureKind, CaptureTier } from './captureContract'
import type {
  PassiveCaptureOffReason,
  PassiveCaptureSettings,
  TabDomainRules,
} from './passiveCapturePolicy'

/**
 * Redacted status, local metrics and current-tab state shared between the background and
 * extension pages. Nothing here carries a Device Token, pairing proof, full page URL, captured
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
 * Why the server refused a capture: `invalid` (400), `conflict` (409),
 * `too-large` (413) or `unsupported` (415).
 */
export const quarantineReasons = ['invalid', 'conflict', 'too-large', 'unsupported'] as const

/** One of the reasons the server refused a capture. */
export type QuarantineReason = (typeof quarantineReasons)[number]

/** Lowercase retention tier property key used in tier-bucketed status and metric objects. */
export type CaptureTierKey = Lowercase<CaptureTier>

/** A count for each retention tier, keyed by the lowercase tier name. */
export interface PendingByTier {
  stream: number
  vault: number
}

/** Maps a `CaptureTier` (`Stream` or `Vault`) to its lowercase object key (`stream` or `vault`). */
export function tierKey(tier: CaptureTier): CaptureTierKey {
  return tier === 'Vault' ? 'vault' : 'stream'
}

/** Outbox counts, without any captured content. */
export interface OutboxSummary {
  /** Captures waiting to be sent with the current pairing. */
  pending: number
  /** `pending` split by tier. Entries queued without a stored tier count as `stream`. */
  pendingByTier: PendingByTier
  /** Captures the server refused, grouped by reason, for the current pairing. */
  quarantined: Array<{ reason: QuarantineReason; count: number }>
  /** Captures queued under another pairing or server, grouped by server origin. */
  held: Array<{ serverOrigin: string; count: number }>
  entryCount: number
  usedBytes: number
  limits: OutboxLimits
}

/** True when the outbox has reached its entry or byte limit, so new captures are refused. */
export function isOutboxFull(outbox: OutboxSummary): boolean {
  return (
    outbox.entryCount >= outbox.limits.maxEntries || outbox.usedBytes >= outbox.limits.maxTotalBytes
  )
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

/** One of the reasons outbox delivery stopped. */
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
   * Whether the browser currently grants optional website access for passive capture,
   * independent of the owner's pause switch.
   */
  websiteAccess: boolean
  /** True while the outbox is sending captures to the server. */
  syncing: boolean
  /** Local capture and delivery counters plus the recent activity log. */
  metrics: ExtensionMetrics
}

/** Number of captures for each capture kind. */
export type CountsByKind = Record<CaptureKind, number>

/** Number of captures for each tier and kind, such as delivered Stream images. */
export interface CountsByTier {
  stream: CountsByKind
  vault: CountsByKind
}

/**
 * Capture and delivery counters for one window of time (today or all time). Byte totals are
 * UTF-8 sizes of the request bodies.
 */
export interface CaptureCounters {
  /** Captures written to the outbox. */
  queued: CountsByTier
  /** Captures the server accepted, including those sent with deduplicated image bytes. */
  delivered: CountsByTier
  /** Deliveries where preflight showed the server already had the image bytes. */
  dedupHits: number
  /** Bytes sent to the server in accepted deliveries. */
  bytesUploaded: number
  /** Bytes the extension did not send because preflight found them on the server. */
  bytesSaved: number
  /** Delivery attempts that failed for a temporary reason and will run again. */
  retries: number
  /** Captures the server refused and the outbox set aside. */
  quarantined: number
  /** Captures refused locally because the outbox was full or the capture was too large. */
  dropped: number
}

/** Returns counters with every count at zero. Each call returns a new object. */
export function emptyCaptureCounters(): CaptureCounters {
  return {
    queued: emptyCountsByTier(),
    delivered: emptyCountsByTier(),
    dedupHits: 0,
    bytesUploaded: 0,
    bytesSaved: 0,
    retries: 0,
    quarantined: 0,
    dropped: 0,
  }
}

/** Returns zeroed webpage and image counts for both retention tiers. */
function emptyCountsByTier(): CountsByTier {
  return { stream: { webpage: 0, image: 0 }, vault: { webpage: 0, image: 0 } }
}

/** Most entries the recent activity log keeps. Older entries drop off the end. */
export const maxRecentActivity = 20

/**
 * Where a capture is in its life:
 * - `queued`: waiting in the outbox.
 * - `delivered`: the server accepted it.
 * - `deduped`: the server accepted it, and preflight let the extension skip image bytes.
 * - `quarantined`: the server refused it.
 * - `dropped`: the extension refused it before queueing.
 */
export type RecentActivityOutcome = 'queued' | 'delivered' | 'deduped' | 'quarantined' | 'dropped'

/** Why the extension dropped a capture: the outbox was full, or the capture was too large. */
export type RecentActivityDropReason = 'outbox-full' | 'too-large'

/**
 * One capture in the recent activity log. It keeps only the host name and a short title, never
 * the full URL, the payload or server error text. Private windows are never logged.
 */
export interface RecentActivityItem {
  /** Matches the `activityId` stored on the outbox entry, so delivery can update it in place. */
  id: string
  tier: CaptureTier
  kind: CaptureKind
  /** Host name of the captured page, without path, query, fragment or credentials. */
  host: string | null
  /** Page title, cut to at most 120 characters. */
  title: string | null
  outcome: RecentActivityOutcome
  /**
   * A `QuarantineReason` when `outcome` is `quarantined`, a `RecentActivityDropReason` when it
   * is `dropped`, otherwise null.
   */
  reason: QuarantineReason | RecentActivityDropReason | null
  /** Serialized size of the capture in UTF-8 bytes. */
  byteSize: number
  /** Bytes skipped after a preflight hash hit; zero unless `outcome` is `deduped`. */
  savedBytes: number
  /** When the capture was queued or dropped. */
  createdAt: number
  /** When `outcome` last changed. */
  updatedAt: number
}

/** Local capture and delivery metrics. They stay in the extension and are never uploaded. */
export interface ExtensionMetrics {
  /** Local calendar day that `today` covers, as `YYYY-MM-DD`. */
  day: string
  today: CaptureCounters
  allTime: CaptureCounters
  /** When the all-time window started: first use, or the last reset. */
  startedAt: number
  lastCapturedAt: number | null
  lastDeliveredAt: number | null
  /** Newest first, at most `maxRecentActivity` entries. */
  recent: RecentActivityItem[]
}

/** Returns zeroed metrics whose all-time window and local day start at `now`. */
export function emptyExtensionMetrics(now: number): ExtensionMetrics {
  return {
    day: localDayKey(now),
    today: emptyCaptureCounters(),
    allTime: emptyCaptureCounters(),
    startedAt: now,
    lastCapturedAt: null,
    lastDeliveredAt: null,
    recent: [],
  }
}

/** Formats a timestamp as its local calendar day, `YYYY-MM-DD`, in the browser's time zone. */
export function localDayKey(timestamp: number): string {
  const date = new Date(timestamp)
  const year = String(date.getFullYear()).padStart(4, '0')
  const month = String(date.getMonth() + 1).padStart(2, '0')
  const day = String(date.getDate()).padStart(2, '0')
  return `${year}-${month}-${day}`
}

/**
 * Why passive capture is inactive in the current tab, extending policy skip reasons with
 * `website-access-missing`.
 */
export type PassiveTabOffReason = PassiveCaptureOffReason | 'website-access-missing'

/**
 * Progress on the tab's current route: `observing` until the webpage capture is queued, then
 * `captured`.
 */
export type CurrentTabPhase = 'observing' | 'captured'

/** What the passive observer has queued on the tab's current route. */
export interface CurrentTabSessionProgress {
  phase: CurrentTabPhase
  /** Viewport images queued on this route. */
  imagesCaptured: number
}

/** Fields shared by every current-tab status. */
interface CurrentTabBase extends TabDomainRules {
  tabId: number
}

/** Passive capture status of one tab, as the popup shows it. */
export type CurrentTabStatus =
  | (CurrentTabBase & { capture: 'none'; reason: PassiveTabOffReason })
  | (CurrentTabBase & {
      capture: 'pages' | 'pages-and-images'
      /** Null when no observer has reported from the page yet. */
      progress: CurrentTabSessionProgress | null
    })
