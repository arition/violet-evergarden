import { browser } from 'wxt/browser'
import type { Browser } from 'wxt/browser'
import type {
  BackgroundProblem,
  BackgroundReply,
  BackgroundRequest,
} from '@/lib/backgroundMessages'
import type { QueuedCapture } from '@/lib/captureContract'
import { emptyExtensionMetrics } from '@/lib/extensionStatus'
import type { ExtensionStatus } from '@/lib/extensionStatus'
import {
  evaluatePassiveCapture,
  maxDomainRules,
  parseRuleDomain,
  withDomainRule,
  withoutDomainRule,
} from '@/lib/passiveCapturePolicy'
import type { PassiveCaptureDecision, PassiveCaptureSettings } from '@/lib/passiveCapturePolicy'
import { parseServerOrigin } from '@/lib/serverOrigin'
import type { ServerOrigin } from '@/lib/serverOrigin'
import { hasWebsiteAccess } from '@/lib/websiteAccess'
import { isBoundTo } from './captureOutbox'
import type { CaptureOutbox, EnqueueResult, OutboxBinding } from './captureOutbox'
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
import {
  OutboxCourier,
  clearDeliveryStatus,
  loadDeliveryStatus,
  outboxRetryAlarm,
} from './outboxCourier'
import {
  buildPassiveTabContext,
  loadPassiveCaptureSettings,
  savePassiveCaptureSettings,
} from './passiveCaptureSettings'
import { PassiveTabSessions } from './passiveTabSessions'
import { VaultCapture } from './vaultCapture'
import type { VaultCaptureOptions } from './vaultCapture'

/** Dependencies of the background service. Tests pass an in-memory outbox and a fixed clock. */
export interface BackgroundServiceOptions {
  outbox: CaptureOutbox
  now?: () => number
  random?: () => number
  createPairingId?: () => string
  createPassiveSessionId?: () => string
  vault?: VaultCaptureOptions
}

/** Result of queueing a capture from background code. */
export type QueueCaptureResult = EnqueueResult | { ok: false; reason: 'not-connected' }

/**
 * Background-side owner of the Device Token, pairing, the offline outbox and passive capture.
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
  private readonly courier: OutboxCourier
  private readonly now: () => number
  private readonly createPairingId: () => string
  private passiveSettingsQueue: Promise<void> = Promise.resolve()

  constructor(options: BackgroundServiceOptions) {
    this.outbox = options.outbox
    this.now = options.now ?? Date.now
    this.createPairingId = options.createPairingId ?? (() => crypto.randomUUID())
    this.courier = new OutboxCourier(this.outbox, this.now, options.random)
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
    const result = await this.outbox.enqueue(bindingOf(connection), capture, this.now())
    if (result.ok) {
      void this.courier.deliver()
    }
    return result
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
    try {
      const [connection, settings] = await Promise.all([
        loadConnection(),
        loadPassiveCaptureSettings(),
      ])
      return evaluatePassiveCapture(buildPassiveTabContext(tab), {
        pairedServerOrigin: connection?.serverOrigin ?? null,
        settings,
      })
    } catch {
      return { capture: 'none', reason: 'settings-unavailable' }
    }
  }

  /** Handles the outbox retry and pairing poll alarms. */
  async handleAlarm(name: string) {
    if (name === outboxRetryAlarm) {
      await this.resume()
    } else if (name === pairingPollAlarm) {
      await this.pollPairing()
    }
  }

  /** Builds the redacted status shown by settings and the popup. */
  async status(): Promise<ExtensionStatus> {
    const connection = await loadConnection()
    const [issue, pairing, outbox, delivery, passiveCapture, websiteAccess] = await Promise.all([
      loadConnectionIssue(),
      loadPairingView(),
      this.outbox.summarize(connection === null ? null : bindingOf(connection)),
      loadDeliveryStatus(),
      loadPassiveCaptureSettings(),
      hasWebsiteAccess(),
    ])
    return {
      connection: connection === null ? null : viewConnection(connection),
      issue,
      pairing,
      outbox,
      delivery,
      passiveCapture,
      websiteAccess,
      // Placeholders until the courier reports delivery and a metrics store exists.
      syncing: false,
      metrics: emptyExtensionMetrics(this.now()),
    }
  }

  /** Carries out one request from an extension page and replies with fresh status. */
  async handleRequest(request: BackgroundRequest): Promise<BackgroundReply> {
    const outcome = await this.carryOut(request)
    const reply: BackgroundReply = {
      status: await this.status(),
      problem: outcome.problem,
      retryAfterSeconds: outcome.retryAfterSeconds,
    }
    if (request.type === 'tab/status') {
      // Tab status is not evaluated yet, so the popup treats the tab as unknown.
      reply.tabStatus = null
    }
    return reply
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
      case 'metrics/reset':
        // Metrics are not persisted yet, so reset has nothing to clear.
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
