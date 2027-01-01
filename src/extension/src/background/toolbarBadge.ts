import { browser } from 'wxt/browser'
import { isOutboxFull } from '@/lib/extensionStatus'
import type { CaptureCounters, ExtensionStatus } from '@/lib/extensionStatus'
import {
  describeDelivery,
  describePassiveOffReason,
  describeSyncHealth,
  formatCaptureCount,
  syncHealthOf,
} from '@/lib/statusText'

/**
 * Global toolbar badge and tooltip controller. Calls here omit `tabId` so per-tab badges set by
 * `showImageSaveResult` stay visible on their tab until it navigates.
 */

/** Background and text colors for the global toolbar badge. */
export const toolbarBadgeColors = {
  attention: '#b91c1c',
  pending: '#6d28d9',
  paused: '#525252',
  text: '#ffffff',
} as const

/** Largest pending count the badge shows as a number. Larger counts read `99+`. */
const maxBadgeCount = 99

/**
 * Which global badge the toolbar shows, from highest priority to lowest:
 * - `attention`: an issue needs attention (rejected token, delivery error, quarantined or full
 *   outbox, or missing website access while passive capture is unpaused).
 * - `pending`: captures are waiting in the outbox.
 * - `paused`: the owner paused passive capture.
 * - `quiet`: healthy and idle, or not paired yet.
 */
export type ToolbarBadgeKind = 'attention' | 'pending' | 'paused' | 'quiet'

/** What the global badge and tooltip show for one `ExtensionStatus`. */
export interface ToolbarBadgeView {
  kind: ToolbarBadgeKind
  /** Badge text; empty for `quiet`. */
  text: string
  /** Badge background color, or null when `text` is empty (`quiet`). */
  backgroundColor: string | null
  /** Tooltip shown when hovering the toolbar button. */
  title: string
}

/**
 * Global badge methods called by `ToolbarBadge`. Detail objects omit `tabId`, so this interface
 * cannot overwrite a per-tab badge. `setBadgeTextColor` is optional because older Firefox and
 * Chromium releases lack it.
 */
export interface ToolbarActionApi {
  setBadgeText(details: { text: string }): Promise<void>
  setBadgeBackgroundColor(details: { color: string }): Promise<void>
  setBadgeTextColor?(details: { color: string }): Promise<void>
  setTitle(details: { title: string }): Promise<void>
}

/**
 * Returns the browser's toolbar action API: `action` under MV3, `browserAction` in Firefox's MV2
 * build, or undefined when neither exists.
 */
export function toolbarActionApi(): ToolbarActionApi | undefined {
  const runtimeBrowser = browser as unknown as {
    action?: ToolbarActionApi
    browserAction?: ToolbarActionApi
  }
  return runtimeBrowser.action ?? runtimeBrowser.browserAction
}

/** Derives the global badge and tooltip from the current extension status. */
export function toolbarBadgeViewOf(status: ExtensionStatus): ToolbarBadgeView {
  const isConnected = status.connection !== null
  const isPaused = status.passiveCapture.paused
  const pendingCount = status.outbox.pending

  const problem = describeAttentionProblem(status)
  if (problem !== null) {
    return {
      kind: 'attention',
      text: '!',
      backgroundColor: toolbarBadgeColors.attention,
      title: formatTooltip(status, `Needs attention. ${problem}`),
    }
  }
  if (isConnected && pendingCount > 0) {
    return {
      kind: 'pending',
      text: pendingCount > maxBadgeCount ? `${maxBadgeCount}+` : String(pendingCount),
      backgroundColor: toolbarBadgeColors.pending,
      title: formatTooltip(
        status,
        `${formatCaptureCount(pendingCount)} waiting to send.`,
        isPaused ? describePassiveOffReason('paused') : null,
      ),
    }
  }
  if (isConnected && isPaused) {
    return {
      kind: 'paused',
      text: '||',
      backgroundColor: toolbarBadgeColors.paused,
      title: formatTooltip(status, describePassiveOffReason('paused')),
    }
  }
  return {
    kind: 'quiet',
    text: '',
    backgroundColor: null,
    title: formatTooltip(status, `${describeSyncHealth(syncHealthOf(status))}.`),
  }
}

/**
 * Describes the highest-priority problem that warrants an `!` badge, or returns null when none
 * applies. Checks run from most blocking to least, starting with a rejected token.
 */
function describeAttentionProblem(status: ExtensionStatus): string | null {
  if (status.issue !== null) {
    return 'The server rejected this device’s token. Pair again in settings.'
  }
  if (status.delivery !== null) {
    return describeDelivery(status.delivery)
  }
  const quarantinedCount = status.outbox.quarantined.reduce(
    (total, group) => total + group.count,
    0,
  )
  if (quarantinedCount > 0) {
    return `The server refused ${formatCaptureCount(quarantinedCount)}. Review them in settings.`
  }
  if (isOutboxFull(status.outbox)) {
    return 'The outbox is full. Send or discard queued captures in settings.'
  }
  if (status.connection !== null && !status.passiveCapture.paused && !status.websiteAccess) {
    return describePassiveOffReason('website-access-missing')
  }
  return null
}

/** Formats the multi-line toolbar tooltip with the product prefix and today's capture count. */
function formatTooltip(
  status: ExtensionStatus,
  summary: string,
  extraLine: string | null = null,
): string {
  const lines = [`Violet Evergarden: ${summary}`, extraLine, formatTodayCaptureLine(status)]
  return lines.filter((line) => line !== null).join('\n')
}

/**
 * Returns the "Today" tooltip line while paired, or when metrics kept captures from an earlier
 * pairing. Returns null before the first capture on an unpaired install.
 */
function formatTodayCaptureLine(status: ExtensionStatus): string | null {
  const todayCount = sumQueuedCaptures(status.metrics.today)
  if (status.connection === null && todayCount === 0) {
    return null
  }
  return `Today: ${formatCaptureCount(todayCount)}`
}

/** Sums captures written to the outbox across both tiers and both capture kinds. */
function sumQueuedCaptures(counters: CaptureCounters): number {
  const { stream, vault } = counters.queued
  return stream.webpage + stream.image + vault.webpage + vault.image
}

/**
 * Keeps the global toolbar badge and tooltip in step with `ExtensionStatus`.
 *
 * Updates run one at a time in call order so a slow browser call cannot let an older status
 * overwrite a newer one. Unchanged views skip browser calls. Failed browser calls are ignored so a
 * badge error cannot fail background work, and the cached view is cleared so the next update
 * writes every field again.
 */
export class ToolbarBadge {
  private readonly action: ToolbarActionApi | undefined
  private updateQueue: Promise<void> = Promise.resolve()
  private appliedView: ToolbarBadgeView | null = null

  /** Creates a badge controller using `action`, defaulting to the browser's toolbar action API. */
  constructor(action: ToolbarActionApi | undefined = toolbarActionApi()) {
    this.action = action
  }

  /** Updates the global badge and tooltip for `status`. The returned promise never rejects. */
  update(status: ExtensionStatus): Promise<void> {
    const action = this.action
    if (action === undefined) {
      return Promise.resolve()
    }
    const view = toolbarBadgeViewOf(status)
    this.updateQueue = this.updateQueue.then(() => this.apply(action, view))
    return this.updateQueue
  }

  /** Writes `view` to `action` unless an identical view is already showing. */
  private async apply(action: ToolbarActionApi, view: ToolbarBadgeView): Promise<void> {
    if (this.appliedView !== null && isSameBadgeView(this.appliedView, view)) {
      return
    }
    try {
      if (view.backgroundColor !== null) {
        await action.setBadgeBackgroundColor({ color: view.backgroundColor })
        if (typeof action.setBadgeTextColor === 'function') {
          await action.setBadgeTextColor({ color: toolbarBadgeColors.text })
        }
      }
      await action.setBadgeText({ text: view.text })
      await action.setTitle({ title: view.title })
      this.appliedView = view
    } catch {
      // Clear cached state so the next update writes every field again.
      this.appliedView = null
    }
  }
}

/** True when two views write the same text, color, and tooltip to the toolbar. */
function isSameBadgeView(left: ToolbarBadgeView, right: ToolbarBadgeView): boolean {
  return (
    left.text === right.text &&
    left.backgroundColor === right.backgroundColor &&
    left.title === right.title
  )
}
