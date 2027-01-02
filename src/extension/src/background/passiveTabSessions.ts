import { browser } from 'wxt/browser'
import type { Browser } from 'wxt/browser'
import { decodeBase64 } from '@/lib/base64'
import type { QueuedCapture } from '@/lib/captureContract'
import { sanitizeCaptureUrl, selectCanonicalPageUrl } from '@/lib/captureUrl'
import type { CurrentTabSessionProgress } from '@/lib/extensionStatus'
import type { PassiveCaptureDecision, PassiveCaptureThresholds } from '@/lib/passiveCapturePolicy'
import { maxPassiveImageBytes } from '@/lib/passiveObservation'
import type {
  PassiveBackgroundCommand,
  PassiveContentRequest,
  PassiveObservationMode,
  PassiveSessionReply,
} from '@/lib/passiveObservation'
import { hasWebsiteAccess } from '@/lib/websiteAccess'
import type { OutboxBinding } from './captureOutbox'
import { bindingOf, loadConnection } from './deviceConnection'
import { inspectImageBytes } from './imageBytes'

/** Built content script that observes pages, injected only into tabs the policy allows. */
export const passiveObserverScript = '/content-scripts/passive.js'

/** A policy decision for a tab and the capture thresholds from the same settings read. */
export interface PassiveCaptureConfig {
  decision: PassiveCaptureDecision
  thresholds: PassiveCaptureThresholds
}

/** The parts of the background service that passive sessions use. */
export interface PassiveCaptureGate {
  passiveCaptureConfigFor(
    tab: Pick<Browser.tabs.Tab, 'url' | 'incognito'>,
  ): Promise<PassiveCaptureConfig>
  queueCapture(capture: QueuedCapture, expected: OutboxBinding): Promise<{ ok: boolean }>
}

/** Per-route capture progress for a running observer session. */
interface RouteProgress {
  url: string
  hasPageCapture: boolean
  imagesCaptured: number
}

/** One running observer: the document it lives in, its allowed mode, and current-route progress. */
interface PassiveSession {
  id: string
  binding: OutboxBinding
  /** Chromium's ID of the document the observer runs in. Firefox does not report one. */
  documentId: string | undefined
  mode: Exclude<PassiveObservationMode, 'none'>
  route: RouteProgress
}

/** Allowed passive capture mode and thresholds for a tab. */
interface AllowedTabAccess {
  mode: Exclude<PassiveObservationMode, 'none'>
  thresholds: PassiveCaptureThresholds
}

/**
 * What an observer may do in a tab. Thresholds come only with an allowed mode, so a reply can
 * never grant capture without them.
 */
type PassiveTabAccess = { mode: 'none' } | AllowedTabAccess

const noAccess: PassiveTabAccess = { mode: 'none' }

/** Most image hashes remembered per background run, so one image is queued once per page. */
const maxRememberedImages = 512

/**
 * Background side of passive observation. It decides when the observer content script may run
 * in a tab, binds each running observer to its tab and document, and checks every capture
 * again before it reaches the outbox.
 *
 * The observer is injected only into a loaded tab that is the active tab of the focused window,
 * while the browser grants website access and `passiveCaptureConfigFor` allows the tab's own
 * `tabs.Tab` record, so blocked, private and sensitive pages never run its code. A running
 * observer keeps its session while the owner switches away (it pauses itself), but every
 * capture again needs the tab to be active in the focused window. Anything missing or
 * unreadable counts as not allowed.
 */
export class PassiveTabSessions {
  private readonly gate: PassiveCaptureGate
  private readonly createSessionId: () => string
  private readonly sessions = new Map<number, PassiveSession>()
  private readonly queuedImages = new Set<string>()

  constructor(gate: PassiveCaptureGate, createSessionId: () => string = () => crypto.randomUUID()) {
    this.gate = gate
    this.createSessionId = createSessionId
  }

  /**
   * Re-evaluates one tab after it was activated, loaded or navigated, or after settings changed.
   * A running observer gets the new decision. A tab without one gets the script, but only while
   * it is loaded and is the active tab of the focused window.
   */
  async observeTab(tabId: number) {
    const session = this.sessions.get(tabId)
    if (session !== undefined) {
      // Switching tabs or windows only pauses an observer, which it notices itself; the
      // background stops it when the policy, the URL or the website grant says so.
      // `passive/policy` carries no thresholds; an open route keeps the ones it started with.
      const {
        access: { mode },
      } = await this.evaluateTab(tabId, false)
      if (this.sessions.get(tabId) !== session) {
        return
      }
      if (mode === 'none') {
        this.sessions.delete(tabId)
      } else {
        session.mode = mode
      }
      const command: PassiveBackgroundCommand = {
        type: 'passive/policy',
        sessionId: session.id,
        capture: mode,
      }
      if ((await this.command(tabId, session, command)) || mode === 'none') {
        return
      }
      // The observer is gone, for example after a full page load. Start over for this document.
      if (this.sessions.get(tabId) === session) {
        this.sessions.delete(tabId)
      }
    }
    const { tab, access } = await this.evaluateTab(tabId, true)
    if (access.mode === 'none' || tab?.status !== 'complete') {
      return
    }
    // An observer that outlived a background restart answers the ping and asks for a new session.
    if (await this.command(tabId, undefined, { type: 'passive/ping' })) {
      return
    }
    try {
      await browser.scripting.executeScript({
        target: { tabId, frameIds: [0] },
        files: [passiveObserverScript],
      })
    } catch {
      // Restricted pages such as browser stores refuse scripts; they are simply not observed.
    }
  }

  /** Re-evaluates every observed tab and the focused window's active tab, after settings changed. */
  async refreshAll() {
    const tabIds = new Set(this.sessions.keys())
    const active = await findFocusedActiveTab()
    if (active !== undefined) {
      tabIds.add(active)
    }
    await Promise.all([...tabIds].map((tabId) => this.observeTab(tabId)))
  }

  /** Stop pending reads and restart dwell time under the new pairing. */
  async restartForPairing() {
    const previous = [...this.sessions]
    this.sessions.clear()
    this.queuedImages.clear()
    await Promise.all(
      previous.map(([tabId, session]) =>
        this.command(tabId, session, {
          type: 'passive/policy',
          sessionId: session.id,
          capture: 'none',
        }),
      ),
    )
    await this.observeFocusedTab()
  }

  /** Starts observing the active tab of the window that just gained focus. */
  async observeFocusedTab() {
    const active = await findFocusedActiveTab()
    if (active !== undefined) {
      await this.observeTab(active)
    }
  }

  /** Forgets a closed tab. */
  forgetTab(tabId: number) {
    this.sessions.delete(tabId)
  }

  /**
   * Returns current-route capture progress for `tabId` when an active observer session matches
   * `currentUrl`, or null otherwise. Progress is kept in memory only and resets on worker restart.
   */
  progressFor(tabId: number, currentUrl: string | undefined): CurrentTabSessionProgress | null {
    const session = this.sessions.get(tabId)
    if (session === undefined || currentUrl === undefined || session.route.url !== currentUrl) {
      return null
    }
    return {
      phase: session.route.hasPageCapture ? 'captured' : 'observing',
      imagesCaptured: session.route.imagesCaptured,
    }
  }

  /**
   * Answers a request from an observer. The sender must be this extension's content script in
   * a tab's top frame, at the URL the request names. Every request re-checks the tab; page and
   * image captures also need the session the background issued to that same document.
   */
  async handleRequest(
    request: PassiveContentRequest,
    sender: Browser.runtime.MessageSender,
  ): Promise<PassiveSessionReply> {
    const tabId = sender.tab?.id
    if (sender.id !== browser.runtime.id || tabId === undefined || sender.frameId !== 0) {
      return stopped
    }
    const requestUrl = request.type === 'passive/image' ? request.pageUrl : request.url
    if (request.type === 'passive/hello') {
      const connection = await loadConnection()
      const access = await this.evaluateDocument(tabId, sender, requestUrl, false)
      if (connection === null || access.mode === 'none') {
        this.sessions.delete(tabId)
        return stopped
      }
      const session: PassiveSession = {
        id: this.createSessionId(),
        binding: bindingOf(connection),
        documentId: sender.documentId,
        mode: access.mode,
        route: createRouteProgress(requestUrl),
      }
      this.sessions.set(tabId, session)
      return activeReply(session.id, access, false)
    }

    const session = this.sessions.get(tabId)
    if (
      session === undefined ||
      session.id !== request.sessionId ||
      session.documentId !== sender.documentId
    ) {
      // A replaced or stopped observer; the current session, if any, stays as it is.
      return stopped
    }
    // Build the capture first, so the policy check below is the last step before the outbox.
    const prepared =
      request.type === 'passive/page'
        ? buildPageCapture(request)
        : request.type === 'passive/image'
          ? await this.buildImageCapture(request)
          : null
    // A capture also needs the tab to be the active tab of the focused window right now.
    const access = await this.evaluateDocument(tabId, sender, requestUrl, prepared !== null)
    // The session may have been replaced or stopped while the tab was being checked.
    if (this.sessions.get(tabId) !== session) {
      return stopped
    }
    if (access.mode === 'none') {
      if (prepared === null) {
        this.sessions.delete(tabId)
        return stopped
      }
      // The owner switched away just before the capture; drop it but keep the session.
      const sessionAccess = await this.evaluateDocument(tabId, sender, requestUrl, false)
      if (sessionAccess.mode === 'none' || this.sessions.get(tabId) !== session) {
        this.sessions.delete(tabId)
        return stopped
      }
      return activeReply(session.id, sessionAccess, false)
    }
    const { mode } = access
    session.mode = mode
    // `evaluateDocument` confirmed `requestUrl` matches `tab.url`, so any change is a route transition.
    if (requestUrl !== session.route.url) {
      session.route = createRouteProgress(requestUrl)
    }
    const canQueue =
      prepared !== null && (request.type === 'passive/page' || mode === 'pages-and-images')
    const isQueued =
      canQueue && (await this.gate.queueCapture(prepared.capture, session.binding)).ok
    if (isQueued && prepared.imageKey !== null) {
      this.rememberImage(prepared.imageKey)
    }
    // Another request may have moved the session to a newer route while this capture was queued.
    if (isQueued && this.sessions.get(tabId) === session && session.route.url === requestUrl) {
      if (request.type === 'passive/page') {
        session.route.hasPageCapture = true
      } else {
        session.route.imagesCaptured += 1
      }
    }
    return activeReply(session.id, access, isQueued)
  }

  /**
   * Builds a passive `Stream` image capture linked to its page. The bytes are checked and
   * hashed here, and stay in the capture so nothing is lost if the server's copy disappears
   * before upload; the outbox courier sends only the hash when it can. An image already
   * queued for the same page in this background run is skipped.
   */
  private async buildImageCapture(
    request: Extract<PassiveContentRequest, { type: 'passive/image' }>,
  ): Promise<PreparedCapture | null> {
    const bytes = decodeBase64(request.bytes)
    if (bytes === null || bytes.length === 0 || bytes.length > maxPassiveImageBytes) {
      return null
    }
    const image = await inspectImageBytes(bytes)
    const sourcePageUrl = selectCanonicalPageUrl(request.pageUrl, request.canonicalPageUrl)
    if (image === null || sourcePageUrl === null) {
      return null
    }
    const imageKey = `${image.sha256} ${sourcePageUrl}`
    if (this.queuedImages.has(imageKey)) {
      return null
    }
    return {
      imageKey,
      capture: {
        kind: 'image',
        request: {
          tier: 'Stream',
          sha256: image.sha256,
          bytes: request.bytes,
          url: request.imageUrl === null ? null : sanitizeCaptureUrl(request.imageUrl),
          sourcePageUrl,
          title: request.title,
        },
      },
    }
  }

  /** Remembers a queued image, forgetting the oldest once the set is full. */
  private rememberImage(key: string) {
    this.queuedImages.add(key)
    if (this.queuedImages.size > maxRememberedImages) {
      const [oldest] = this.queuedImages
      if (oldest !== undefined) {
        this.queuedImages.delete(oldest)
      }
    }
  }

  /**
   * Decides for the document that sent a request. The URL the request names must be the tab's
   * current URL as the browser reports it, and on the same origin as the document the browser
   * says sent the message. (Chromium's `sender.url` keeps the URL the document loaded with, so
   * it does not follow History API route changes, but a document can never change its origin.)
   */
  private async evaluateDocument(
    tabId: number,
    sender: Browser.runtime.MessageSender,
    requestUrl: string,
    requireActive: boolean,
  ): Promise<PassiveTabAccess> {
    const { tab, access } = await this.evaluateTab(tabId, requireActive)
    const isSameDocument =
      tab?.url === requestUrl &&
      sender.url !== undefined &&
      originOf(sender.url) !== null &&
      originOf(sender.url) === originOf(requestUrl)
    return isSameDocument ? access : noAccess
  }

  /**
   * Reads the tab and the website grant, and asks the policy about the tab's own record. With
   * `requireActive`, the tab must also be the active tab of the focused window. An allowed tab
   * comes back with the thresholds from the settings the policy just read.
   */
  private async evaluateTab(
    tabId: number,
    requireActive: boolean,
  ): Promise<{ tab: Browser.tabs.Tab | undefined; access: PassiveTabAccess }> {
    let tab: Browser.tabs.Tab | undefined
    try {
      tab = await browser.tabs.get(tabId)
      if (tab === undefined) {
        return { tab, access: noAccess }
      }
      if (
        requireActive &&
        (tab.active !== true || (await browser.windows.get(tab.windowId))?.focused !== true)
      ) {
        return { tab, access: noAccess }
      }
    } catch {
      return { tab: undefined, access: noAccess }
    }
    if (!(await hasWebsiteAccess())) {
      return { tab, access: noAccess }
    }
    const { decision, thresholds } = await this.gate.passiveCaptureConfigFor(tab)
    return {
      tab,
      access: decision.capture === 'none' ? noAccess : { mode: decision.capture, thresholds },
    }
  }

  /** Sends a command to a tab's top-frame observer. Resolves false when no observer answered. */
  private async command(
    tabId: number,
    session: PassiveSession | undefined,
    command: PassiveBackgroundCommand,
  ): Promise<boolean> {
    try {
      const options: Browser.tabs.MessageSendOptions = { frameId: 0 }
      if (session?.documentId !== undefined) {
        options.documentId = session.documentId
      }
      return (await browser.tabs.sendMessage(tabId, command, options)) === true
    } catch {
      return false
    }
  }
}

const stopped: PassiveSessionReply = { capture: 'none', queued: false }

/** Builds the reply that keeps a session running with the mode and thresholds just evaluated. */
function activeReply(
  sessionId: string,
  access: AllowedTabAccess,
  queued: boolean,
): PassiveSessionReply {
  return { capture: access.mode, sessionId, queued, thresholds: access.thresholds }
}

/** Creates initial zeroed capture progress for `url`. */
function createRouteProgress(url: string): RouteProgress {
  return { url, hasPageCapture: false, imagesCaptured: 0 }
}

/** The origin of a URL, or null when it cannot be parsed. */
function originOf(url: string): string | null {
  try {
    return new URL(url).origin
  } catch {
    return null
  }
}

/** The ID of the active tab in the focused browser window, if there is one. */
async function findFocusedActiveTab(): Promise<number | undefined> {
  try {
    const window = await browser.windows.getLastFocused()
    if (window?.focused !== true || window.id === undefined) {
      return undefined
    }
    const [active] = await browser.tabs.query({ active: true, windowId: window.id })
    return active?.id
  } catch {
    return undefined
  }
}

/** A capture ready for the outbox, with the key that marks a queued image. */
interface PreparedCapture {
  capture: QueuedCapture
  imageKey: string | null
}

/** Builds a passive `Stream` webpage capture from the observer's readable content. */
function buildPageCapture(
  request: Extract<PassiveContentRequest, { type: 'passive/page' }>,
): PreparedCapture | null {
  const url = sanitizeCaptureUrl(request.url)
  if (url === null) {
    return null
  }
  return {
    imageKey: null,
    capture: {
      kind: 'webpage',
      request: {
        tier: 'Stream',
        url,
        canonicalUrl: selectCanonicalPageUrl(request.url, request.canonicalUrl),
        title: request.title,
        readableMarkdown: request.readableMarkdown,
      },
    },
  }
}
