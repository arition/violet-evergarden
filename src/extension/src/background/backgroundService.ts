import { browser } from 'wxt/browser'
import type { Browser } from 'wxt/browser'
import type {
  BackgroundProblem,
  BackgroundReply,
  BackgroundRequest,
} from '@/lib/backgroundMessages'
import type { QueuedCapture } from '@/lib/captureContract'
import type { CurrentTabStatus, ExtensionStatus } from '@/lib/extensionStatus'
import {
  defaultPassiveCaptureSettings,
  defaultPassiveCaptureThresholds,
  evaluatePassiveCapture,
  inspectTabDomainRules,
  isValidPassiveCaptureThresholds,
  maxDomainRules,
  parseRuleDomain,
  withDomainRule,
  withoutDomainRule,
} from '@/lib/passiveCapturePolicy'
import type {
  PassiveCaptureDecision,
  PassiveCaptureSettings,
  PassiveCaptureThresholds,
} from '@/lib/passiveCapturePolicy'
import { parseServerOrigin } from '@/lib/serverOrigin'
import type { ServerOrigin } from '@/lib/serverOrigin'
import { hasWebsiteAccess } from '@/lib/websiteAccess'
import { describeCapture, isBoundTo } from './captureOutbox'
import type { CaptureOutbox, EnqueueResult, OutboxBinding, OutboxDelivery } from './captureOutbox'
import {
  bindingOf,
  clearConnection,
  loadConnection,
  loadConnectionIssue,
  viewConnection,
} from './deviceConnection'
import type { DeviceConnection } from './deviceConnection'
import {
  approvalPageUrl,
  cancelPairing,
  loadPairingView,
  pairingPollAlarm,
  pollPairing,
  saveManualToken,
  startPairing,
} from './devicePairing'
import type { ExtensionMetricsStore, FinishedActivity } from './extensionMetrics'
import {
  OutboxCourier,
  clearDeliveryStatus,
  loadDeliveryStatus,
  outboxRetryAlarm,
} from './outboxCourier'
import type { OutboxCourierHooks } from './outboxCourier'
import {
  buildPassiveTabContext,
  loadPassiveCaptureSettings,
  savePassiveCaptureSettings,
} from './passiveCaptureSettings'
import { PassiveTabSessions } from './passiveTabSessions'
import type { PassiveCaptureConfig } from './passiveTabSessions'
import { ToolbarBadge } from './toolbarBadge'
import { VaultCapture } from './vaultCapture'
import type { VaultCaptureOptions } from './vaultCapture'

/**
 * Dependencies of the background service. Tests pass in-memory outbox and metrics stores and a
 * controllable clock.
 */
export interface BackgroundServiceOptions {
  outbox: CaptureOutbox
  /** Local counters and recent activity, persisted across disconnects until reset. */
  metrics: ExtensionMetricsStore
  now?: () => number
  random?: () => number
  createPairingId?: () => string
  createPassiveSessionId?: () => string
  vault?: VaultCaptureOptions
  /** Global toolbar badge controller. Defaults to the browser's toolbar action. */
  badge?: ToolbarBadge
}

/** Result of queueing a capture from background code. */
export type QueueCaptureResult = EnqueueResult | { ok: false; reason: 'not-connected' }

/**
 * Background-side owner of the Device Token, pairing, the offline outbox, local metrics, and
 * passive or explicit capture.
 *
 * Extension pages reach it through runtime messages; capture code running in the background
 * calls `queueCapture` directly, passive observers in web pages go through `passiveTabs`, and
 * explicit saves go through `vault`.
 * Device traffic only ever goes to the stored server origin.
 */
export class BackgroundService {
  /** Passive observer sessions in tabs. Every settings or pairing change re-checks them. */
  readonly passiveTabs: PassiveTabSessions
  /** Explicit Vault saves from the popup and the context menu. */
  readonly vault: VaultCapture
  private readonly outbox: CaptureOutbox
  private readonly metrics: ExtensionMetricsStore
  private readonly courier: OutboxCourier
  private readonly badge: ToolbarBadge
  private readonly now: () => number
  private readonly createPairingId: () => string
  private passiveSettingsQueue: Promise<void> = Promise.resolve()
  /** Serializes badge refreshes so each status read starts after the previous badge update finishes. */
  private badgeRefreshTail: Promise<void> = Promise.resolve()
  /** Queued refresh that has not read status yet, shared by callers until it starts. */
  private pendingBadgeRefresh: Promise<ExtensionStatus> | null = null

  constructor(options: BackgroundServiceOptions) {
    this.outbox = options.outbox
    this.metrics = options.metrics
    this.badge = options.badge ?? new ToolbarBadge()
    this.now = options.now ?? Date.now
    this.createPairingId = options.createPairingId ?? (() => crypto.randomUUID())
    this.courier = new OutboxCourier(
      this.outbox,
      this.now,
      options.random,
      this.buildDeliveryHooks(),
    )
    this.passiveTabs = new PassiveTabSessions(this, options.createPassiveSessionId)
    this.vault = new VaultCapture(this, options.vault)
  }

  /**
   * Stores a capture in the outbox under the current pairing, then starts delivery. Without a
   * connection the capture is refused. The pairing must match the click or observer session.
   */
  async queueCapture(
    capture: QueuedCapture,
    expected?: OutboxBinding,
  ): Promise<QueueCaptureResult> {
    const connection = await loadConnection()
    if (connection === null || (expected !== undefined && !isBoundTo(connection, expected))) {
      return { ok: false, reason: 'not-connected' }
    }
    const now = this.now()
    const result = await this.outbox.enqueue(bindingOf(connection), capture, now)
    // Callers reject private-window tabs before queueCapture, so private browsing is never counted.
    const activity = { ...describeCapture(capture), byteSize: result.byteSize }
    if (result.ok) {
      // Record before starting delivery so completion updates this entry in place.
      await this.recordMetric(() =>
        this.metrics.recordQueued({ ...activity, activityId: result.activityId }, now),
      )
      void this.courier.deliver()
    } else {
      const dropReason = result.reason === 'full' ? 'outbox-full' : 'too-large'
      await this.recordMetric(() =>
        this.metrics.recordDropped({ ...activity, reason: dropReason }, now),
      )
    }
    void this.refreshBadge()
    return result
  }

  /**
   * Courier callbacks that record delivery outcomes in `metrics` and trigger non-blocking toolbar
   * badge refreshes so badge I/O never slows outbox draining.
   */
  private buildDeliveryHooks(): OutboxCourierHooks {
    const refreshBadge = () => {
      void this.refreshBadge()
    }
    return {
      onDeliveryStateChange: refreshBadge,
      onDelivered: async ({ delivery, bytesSent, savedBytes, at }) => {
        await this.recordMetric(() =>
          this.metrics.recordDelivered(
            { ...toFinishedActivity(delivery), bytesSent, savedBytes },
            at,
          ),
        )
        refreshBadge()
      },
      onQuarantined: async ({ delivery, reason, at }) => {
        await this.recordMetric(() =>
          this.metrics.recordQuarantined({ ...toFinishedActivity(delivery), reason }, at),
        )
        refreshBadge()
      },
      onRetry: async ({ at }) => {
        await this.recordMetric(() => this.metrics.recordRetry(at))
        refreshBadge()
      },
      onCredentialsRejected: refreshBadge,
    }
  }

  /**
   * Redraws the global toolbar badge and tooltip from fresh status. Refreshes run in order so an
   * older status never overwrites a newer one, and callers that arrive before a queued refresh
   * starts share that run. Never rejects.
   */
  refreshBadge(): Promise<void> {
    return this.refreshBadgeStatus().then(
      () => undefined,
      () => undefined,
    )
  }

  /**
   * Reads fresh status in badge-refresh order, updates the toolbar badge, and returns that status
   * snapshot.
   */
  private refreshBadgeStatus(): Promise<ExtensionStatus> {
    if (this.pendingBadgeRefresh !== null) {
      return this.pendingBadgeRefresh
    }
    const refresh = this.badgeRefreshTail.then(async () => {
      this.pendingBadgeRefresh = null
      const status = await this.status()
      try {
        await this.badge.update(status)
      } catch {
        // Badge failures never fail status reads or background requests.
      }
      return status
    })
    this.pendingBadgeRefresh = refresh
    this.badgeRefreshTail = refresh.then(
      () => undefined,
      () => undefined,
    )
    return refresh
  }

  /**
   * Resumes queued delivery, refreshes tab observers, and redraws the toolbar badge after the
   * background starts or wakes (browsers clear transient badge state on restart).
   */
  async handleStartup(): Promise<void> {
    await Promise.all([this.resume(), this.passiveTabs.refreshAll()])
    await this.refreshBadge()
  }

  /**
   * Delivers queued captures immediately, refreshes tab observers, and updates the toolbar badge
   * after the owner grants server or website access.
   */
  async handlePermissionsAdded(): Promise<void> {
    await Promise.all([this.deliverNow(), this.passiveTabs.refreshAll()])
    await this.refreshBadge()
  }

  /**
   * Refreshes tab observers and updates the toolbar badge after the owner revokes a permission.
   */
  async handlePermissionsRemoved(): Promise<void> {
    await Promise.all([this.passiveTabs.refreshAll(), this.refreshBadge()])
  }

  /** Runs a metrics write and ignores its failure so counting never blocks a capture. */
  private async recordMetric(write: () => Promise<unknown>) {
    try {
      await write()
    } catch {
      // Metrics are best effort; the capture itself is already in the outbox or refused.
    }
  }

  /**
   * Picks up delivery when the background starts or wakes. Pending backoff is respected and
   * its alarm recreated if the browser dropped it.
   */
  resume(): Promise<void> {
    return this.courier.deliver()
  }

  /** Delivers queued captures now, ignoring any backoff. */
  deliverNow(): Promise<void> {
    return this.courier.deliver({ force: true })
  }

  /**
   * Decides what Mode 1 passive capture may do in a tab, from the browser's own tab record,
   * the current pairing and the owner's settings. Any failure to read them turns capture off.
   */
  async passiveCaptureFor(
    tab: Pick<Browser.tabs.Tab, 'url' | 'incognito'>,
  ): Promise<PassiveCaptureDecision> {
    return (await this.evaluatePassiveTab(tab)).decision
  }

  /**
   * Decides passive capture for a tab and returns the capture thresholds from the same settings
   * read, so an observer never receives a decision and thresholds from different saves. When
   * settings cannot be read, capture is off with default thresholds.
   */
  async passiveCaptureConfigFor(
    tab: Pick<Browser.tabs.Tab, 'url' | 'incognito'>,
  ): Promise<PassiveCaptureConfig> {
    const { decision, settings } = await this.evaluatePassiveTab(tab)
    return {
      decision,
      thresholds: { ...(settings?.thresholds ?? defaultPassiveCaptureThresholds) },
    }
  }

  /**
   * Evaluates passive capture for a tab and returns the settings read during evaluation, or null
   * when storage could not be read.
   */
  private async evaluatePassiveTab(
    tab: Pick<Browser.tabs.Tab, 'url' | 'incognito'>,
  ): Promise<{ decision: PassiveCaptureDecision; settings: PassiveCaptureSettings | null }> {
    try {
      const [connection, settings] = await Promise.all([
        loadConnection(),
        loadPassiveCaptureSettings(),
      ])
      const decision = evaluatePassiveCapture(buildPassiveTabContext(tab), {
        pairedServerOrigin: connection?.serverOrigin ?? null,
        settings,
      })
      return { decision, settings }
    } catch {
      return { decision: { capture: 'none', reason: 'settings-unavailable' }, settings: null }
    }
  }

  /**
   * Reports passive capture status for `tabId` from the browser's own tab record: active mode or
   * skip reason, matching domain rules, and current-route observer progress. Returns null when
   * the tab is closed or unreadable.
   */
  async tabStatus(tabId: number): Promise<CurrentTabStatus | null> {
    const tab = await readTab(tabId)
    if (tab === null) {
      return null
    }
    const [{ decision, settings }, hasSiteAccess] = await Promise.all([
      this.evaluatePassiveTab(tab),
      hasWebsiteAccess(),
    ])
    const base = {
      tabId,
      ...inspectTabDomainRules(tab.url, settings ?? defaultPassiveCaptureSettings),
    }
    if (decision.capture === 'none') {
      return { ...base, capture: 'none', reason: decision.reason }
    }
    // Policy allows the page; check optional host permission last so policy exclusions take precedence.
    if (!hasSiteAccess) {
      return { ...base, capture: 'none', reason: 'website-access-missing' }
    }
    return {
      ...base,
      capture: decision.capture,
      progress: this.passiveTabs.progressFor(tabId, tab.url),
    }
  }

  /** Handles the outbox retry and pairing poll alarms, then updates the toolbar badge. */
  async handleAlarm(name: string): Promise<void> {
    if (name === outboxRetryAlarm) {
      await this.resume()
      await this.refreshBadge()
    } else if (name === pairingPollAlarm) {
      await this.pollPairing()
      await this.refreshBadge()
    }
  }

  /** Builds the redacted status shown by settings and the popup. */
  async status(): Promise<ExtensionStatus> {
    const connection = await loadConnection()
    const [issue, pairing, outbox, delivery, passiveCapture, websiteAccess, metrics] =
      await Promise.all([
        loadConnectionIssue(),
        loadPairingView(),
        this.outbox.summarize(connection === null ? null : bindingOf(connection)),
        loadDeliveryStatus(),
        loadPassiveCaptureSettings(),
        hasWebsiteAccess(),
        this.metrics.snapshot(this.now()),
      ])
    return {
      connection: connection === null ? null : viewConnection(connection),
      issue,
      pairing,
      outbox,
      delivery,
      passiveCapture,
      websiteAccess,
      syncing: this.courier.isDelivering,
      metrics,
    }
  }

  /**
   * Carries out one request from an extension page, updates the toolbar badge, and replies with
   * the fresh status snapshot.
   */
  async handleRequest(request: BackgroundRequest): Promise<BackgroundReply> {
    const outcome = await this.carryOut(request)
    const [status, tabStatus] = await Promise.all([
      this.refreshBadgeStatus(),
      request.type === 'tab/status' ? this.tabStatus(request.tabId) : undefined,
    ])
    return {
      status,
      problem: outcome.problem,
      retryAfterSeconds: outcome.retryAfterSeconds,
      ...(tabStatus !== undefined ? { tabStatus } : {}),
    }
  }

  /** Performs the request and reports its problem, if any. */
  private async carryOut(request: BackgroundRequest): Promise<RequestOutcome> {
    switch (request.type) {
      case 'status':
      case 'tab/status':
        return succeeded
      case 'pairing/poll':
        return this.pollPairing()
      case 'pairing/open-approval': {
        const pairing = await loadPairingView()
        if (pairing === null) {
          return { problem: 'expired', retryAfterSeconds: null }
        }
        await browser.tabs.create({ url: approvalPageUrl(pairing) })
        return succeeded
      }
      case 'pairing/cancel':
        await cancelPairing()
        return succeeded
      case 'pairing/start':
      case 'token/save': {
        // Reserve this attempt before even the permission check can race a disconnect.
        const run = await cancelPairing()
        const server = await this.permittedServer(request.serverUrl)
        if ('problem' in server) {
          return server
        }
        const previous = await loadConnection()
        const result =
          request.type === 'pairing/start'
            ? await startPairing(run, server, request.deviceName, this.now())
            : await saveManualToken(
                run,
                server,
                request.deviceName,
                request.token,
                this.now(),
                this.createPairingId(),
              )
        if (!result.ok) {
          return { problem: result.problem, retryAfterSeconds: result.retryAfterSeconds }
        }
        if (result.connection !== undefined) {
          await this.connected(previous, result.connection)
        }
        return succeeded
      }
      case 'disconnect': {
        // Metrics and recent activity stay; only `metrics/reset` clears them.
        await cancelPairing()
        const previous = await loadConnection()
        await clearConnection()
        await clearDeliveryStatus()
        if (previous !== null) {
          await removeHostPermission(previous.serverOrigin)
        }
        await this.passiveTabs.refreshAll()
        return succeeded
      }
      case 'outbox/deliver':
        await this.deliverNow()
        return succeeded
      case 'outbox/retry-conflicts':
      case 'outbox/adopt-held': {
        const connection = await loadConnection()
        // Ignore actions from a settings page that still shows a different server.
        if (connection === null || connection.serverOrigin !== request.serverOrigin) {
          return { problem: 'not-connected', retryAfterSeconds: null }
        }
        if (request.type === 'outbox/retry-conflicts') {
          if ((await this.outbox.retryConflicts(bindingOf(connection))) > 0) {
            await this.resume()
          }
        } else if ((await this.outbox.adoptHeld(bindingOf(connection))) > 0) {
          await this.deliverNow()
        }
        return succeeded
      }
      case 'outbox/discard-held': {
        const connection = await loadConnection()
        await this.outbox.discardHeld(
          request.serverOrigin,
          connection === null ? null : bindingOf(connection),
        )
        return succeeded
      }
      case 'outbox/discard-quarantined': {
        const connection = await loadConnection()
        if (connection === null) {
          return { problem: 'not-connected', retryAfterSeconds: null }
        }
        await this.outbox.discardQuarantined(bindingOf(connection))
        return succeeded
      }
      case 'passive/set-paused':
        return this.updatePassiveSettings((settings) => ({
          ok: true,
          settings: { ...settings, paused: request.paused },
        }))
      case 'passive/set-rule': {
        const domain = parseRuleDomain(request.domain)
        if (domain === null) {
          return { problem: 'invalid-domain', retryAfterSeconds: null }
        }
        return this.updatePassiveSettings((settings) => {
          const isNewRule = !settings.rules.some((rule) => rule.domain === domain)
          if (isNewRule && settings.rules.length >= maxDomainRules) {
            return { ok: false, problem: 'too-many-rules' }
          }
          return { ok: true, settings: withDomainRule(settings, { domain, mode: request.mode }) }
        })
      }
      case 'passive/remove-rule':
        return this.updatePassiveSettings((settings) => ({
          ok: true,
          settings: withoutDomainRule(settings, request.domain),
        }))
      case 'passive/set-thresholds': {
        // `handleRequest` can be called without `isBackgroundRequest`, so check the values again.
        if (!isValidPassiveCaptureThresholds(request.thresholds)) {
          return { problem: 'invalid-thresholds', retryAfterSeconds: null }
        }
        // Copy only known threshold fields so extra message properties never reach storage.
        const thresholds: PassiveCaptureThresholds = {
          pageDwellMs: request.thresholds.pageDwellMs,
          imageVisibleMs: request.thresholds.imageVisibleMs,
          imageVisiblePercent: request.thresholds.imageVisiblePercent,
          minImageSidePx: request.thresholds.minImageSidePx,
          maxImagesPerRoute: request.thresholds.maxImagesPerRoute,
        }
        return this.updatePassiveSettings((settings) => ({
          ok: true,
          settings: { ...settings, thresholds },
        }))
      }
      case 'metrics/reset':
        await this.metrics.reset(this.now())
        return succeeded
    }
  }

  /** Serializes passive capture setting writes so concurrent requests cannot overwrite each other. */
  private updatePassiveSettings(
    change: (
      settings: PassiveCaptureSettings,
    ) => { ok: true; settings: PassiveCaptureSettings } | { ok: false; problem: BackgroundProblem },
  ): Promise<RequestOutcome> {
    const run = this.passiveSettingsQueue.then(async (): Promise<RequestOutcome> => {
      const next = change(await loadPassiveCaptureSettings())
      if (!next.ok) {
        return { problem: next.problem, retryAfterSeconds: null }
      }
      await savePassiveCaptureSettings(next.settings)
      // Observers stop or narrow at once instead of waiting for their next request.
      await this.passiveTabs.refreshAll()
      return succeeded
    })
    this.passiveSettingsQueue = run.then(
      () => undefined,
      () => undefined,
    )
    return run
  }

  /** Checks a pending pairing once and finishes the connection when it was approved. */
  private async pollPairing(): Promise<RequestOutcome> {
    const previous = await loadConnection()
    const result = await pollPairing(this.now(), this.createPairingId)
    switch (result.state) {
      case 'paired':
        await this.connected(previous, result.connection)
        return succeeded
      case 'expired':
        return { problem: 'expired', retryAfterSeconds: null }
      case 'redirected':
        return { problem: 'redirected', retryAfterSeconds: null }
      default:
        return succeeded
    }
  }

  /** Resets delivery for the new pairing and drops access to a server the extension left. */
  private async connected(previous: DeviceConnection | null, connection: DeviceConnection) {
    await clearDeliveryStatus()
    if (previous !== null) {
      await removeHostPermission(previous.serverOrigin, connection.serverOrigin)
    }
    await this.passiveTabs.restartForPairing()
    void this.courier.deliver()
  }

  /** Checks the typed address and that the owner granted access to it from settings. */
  private async permittedServer(serverUrl: string): Promise<ServerOrigin | RequestOutcome> {
    const parsed = parseServerOrigin(serverUrl)
    if (!parsed.ok) {
      return { problem: 'invalid-server', retryAfterSeconds: null }
    }
    if (!(await browser.permissions.contains({ origins: [parsed.server.permissionPattern] }))) {
      return { problem: 'permission-missing', retryAfterSeconds: null }
    }
    return parsed.server
  }
}

/** What a request produced, before fresh status is attached. */
interface RequestOutcome {
  problem: BackgroundProblem | null
  retryAfterSeconds: number | null
}

const succeeded: RequestOutcome = { problem: null, retryAfterSeconds: null }

/** Reads a browser tab by ID, or returns null when the tab is closed or inaccessible. */
async function readTab(tabId: number): Promise<Browser.tabs.Tab | null> {
  try {
    return (await browser.tabs.get(tabId)) ?? null
  } catch {
    return null
  }
}

/** Extracts the redacted activity fields from a finished outbox delivery. */
function toFinishedActivity(delivery: OutboxDelivery): FinishedActivity {
  return {
    tier: delivery.tier,
    kind: delivery.kind,
    host: delivery.host,
    title: delivery.title,
    byteSize: delivery.byteSize,
    activityId: delivery.activityId,
  }
}

/**
 * Gives back the optional host permission for a server the extension no longer uses, unless
 * the new server needs the same pattern (Firefox patterns cover every port on a host).
 */
async function removeHostPermission(serverOrigin: string, keptOrigin?: string) {
  const parsed = parseServerOrigin(serverOrigin)
  const kept = keptOrigin === undefined ? null : parseServerOrigin(keptOrigin)
  if (
    parsed.ok &&
    !(kept?.ok && kept.server.permissionPattern === parsed.server.permissionPattern)
  ) {
    await browser.permissions.remove({ origins: [parsed.server.permissionPattern] })
  }
}

/**
 * Accepts messages only from this extension's own pages, such as settings and the popup.
 * Content scripts run in web pages and cannot manage pairing or settings.
 */
export function isExtensionPageSender(sender: Browser.runtime.MessageSender): boolean {
  return (
    sender.id === browser.runtime.id &&
    typeof sender.url === 'string' &&
    sender.url.startsWith(browser.runtime.getURL('/'))
  )
}
