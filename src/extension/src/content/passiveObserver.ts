import { encodeBase64 } from '@/lib/base64'
import { defaultPassiveCaptureThresholds } from '@/lib/passiveCapturePolicy'
import type { PassiveCaptureThresholds } from '@/lib/passiveCapturePolicy'
import type {
  PassiveBackgroundCommand,
  PassiveContentRequest,
  PassiveObservationMode,
  PassiveSessionReply,
} from '@/lib/passiveObservation'
import { ActiveDwellTimer } from './activeDwellTimer'
import { readImageBytes } from './imageReader'
import { extractReadablePage, findCanonicalHref, readPageTitle } from './readablePage'
import { watchRouteChanges } from './routeWatcher'
import { imageSweeperConfigFor, ViewportImageSweeper } from './viewportImageSweeper'

/** What the observer needs from its environment. Tests pass a jsdom window and a fake background. */
export interface PassiveObserverOptions {
  window: Window
  /** Sends a request to the background. Resolves undefined when the background did not answer. */
  send: (request: PassiveContentRequest) => Promise<PassiveSessionReply | undefined>
  /** Stops the observer for good, as when the extension is reloaded. */
  signal: AbortSignal
  /** Monotonic clock in milliseconds. */
  now?: () => number
}

/**
 * Decision fields shared by session replies and `passive/policy` commands. Session replies carry
 * `queued` and `thresholds` as well, while `passive/policy` carries only the mode and session ID.
 */
type PassiveGrant =
  | { capture: 'none' }
  | { capture: Exclude<PassiveObservationMode, 'none'>; sessionId: string }

/**
 * Passive observer for one document, run as a content script in a tab's top frame.
 *
 * It does nothing until the background grants a session. Then it counts active dwell time on
 * the current route, captures the readable page once the route reaches the page dwell time, and,
 * when the background allows images, reports large viewport images. The background checks the
 * tab again at every step and may stop the observer at any time.
 *
 * Each route keeps the thresholds it started with. The observer takes new thresholds from the
 * background only when a session starts (page load, or after the observer went idle) and when a
 * single-page app moves to another route. Returning to the page, a `passive/ping` while a
 * session runs, and `passive/policy` commands leave them alone, so saving new thresholds in
 * Settings never changes a route halfway through. Pausing or blocking still stops it at once.
 *
 * Any answer other than an explicit permission, including no answer, stops all work. A route
 * change, a return to the page or a `passive/ping` asks the background again. The observer never
 * reads extension storage and never holds the Device Token.
 */
export class PassiveObserver {
  private readonly win: Window
  private readonly send: PassiveObserverOptions['send']
  private readonly signal: AbortSignal
  private readonly dwell: ActiveDwellTimer
  private readonly images: ViewportImageSweeper
  private sessionId: string | null = null
  private mode: PassiveObservationMode = 'none'
  /** Aborted on every route change or stop, cancelling reads and extraction for the old route. */
  private routeWork = new AbortController()
  private imagesThisRoute = 0
  private imageReads: Promise<void> = Promise.resolve()
  private wasActive = false
  private pendingHello: Promise<void> | null = null
  /** Thresholds the current route runs with, taken from the background when the route started. */
  private activeThresholds: PassiveCaptureThresholds = defaultPassiveCaptureThresholds
  /** Whether the current route still needs thresholds from the next granted `hello` or `check`. */
  private needsRouteThresholds = true
  /**
   * Incremented on every route change so an in-flight `hello` or `check` reply for an earlier
   * URL cannot set the new route's thresholds.
   */
  private routeGeneration = 0

  constructor(options: PassiveObserverOptions) {
    this.win = options.window
    this.send = options.send
    this.signal = options.signal
    this.dwell = new ActiveDwellTimer(
      this.activeThresholds.pageDwellMs,
      () => void this.captureRoute(),
      options.now,
    )
    this.images = new ViewportImageSweeper(
      this.win.document,
      (image) => this.queueImage(image),
      imageSweeperConfigFor(this.activeThresholds),
    )
    this.signal.addEventListener('abort', () => this.idle(), { once: true })
  }

  /** Starts listening for activity and route changes, then asks the background for a session. */
  async start() {
    if (this.signal.aborted) {
      return
    }
    const listen = { signal: this.signal }
    this.win.document.addEventListener('visibilitychange', () => this.updateActivity(), listen)
    this.win.addEventListener('focus', () => this.updateActivity(), listen)
    this.win.addEventListener('blur', () => this.updateActivity(), listen)
    // A page leaving, or entering the back/forward cache, stops counting until it is shown again.
    this.win.addEventListener('pagehide', () => this.pause(), listen)
    this.win.addEventListener(
      'pageshow',
      (event) => {
        // A page restored from the back/forward cache may have lost its session.
        if ((event as PageTransitionEvent).persisted) {
          void this.hello()
        }
      },
      listen,
    )
    watchRouteChanges(this.win, () => this.changeRoute(), this.signal)
    this.wasActive = this.isPageActive()
    await this.hello()
  }

  /**
   * Handles a command from the background. Resolves true when this observer is the one the
   * command is for, so the background knows its session is still running in this document.
   */
  handleCommand(command: PassiveBackgroundCommand): boolean {
    if (this.signal.aborted) {
      return false
    }
    if (command.type === 'passive/ping') {
      void this.hello()
      return true
    }
    if (command.sessionId !== this.sessionId) {
      return false
    }
    this.apply(command)
    return true
  }

  /**
   * Asks the background for a new session for the current URL. Overlapping calls share one
   * request, so two sessions are never issued for the same document at once.
   */
  private hello(): Promise<void> {
    if (this.pendingHello !== null) {
      return this.pendingHello
    }
    const url = this.win.location.href
    const routeGeneration = this.routeGeneration
    this.pendingHello = this.request({ type: 'passive/hello', url }).then((reply) => {
      this.pendingHello = null
      this.applyRouteReply(reply, routeGeneration)
      // The route changed while the background was answering; ask about the new URL.
      if (this.win.location.href !== url && !this.signal.aborted) {
        void this.check()
      }
    })
    return this.pendingHello
  }

  /** Asks the background whether the current session still applies to the current URL. */
  private async check() {
    if (this.sessionId === null) {
      await this.hello()
      return
    }
    const routeGeneration = this.routeGeneration
    const reply = await this.request({
      type: 'passive/check',
      sessionId: this.sessionId,
      url: this.win.location.href,
    })
    this.applyRouteReply(reply, routeGeneration)
  }

  /**
   * Applies a `passive/hello` or `passive/check` reply. When the route still needs its
   * thresholds and did not change while the request was in flight, the reply's thresholds
   * are applied first so dwell and image waits start with them.
   */
  private applyRouteReply(reply: PassiveSessionReply, routeGeneration: number) {
    if (
      reply.capture !== 'none' &&
      this.needsRouteThresholds &&
      routeGeneration === this.routeGeneration &&
      !this.signal.aborted
    ) {
      this.needsRouteThresholds = false
      this.activeThresholds = reply.thresholds
      this.dwell.setThreshold(reply.thresholds.pageDwellMs)
      this.images.configure(imageSweeperConfigFor(reply.thresholds))
    }
    this.apply(reply)
  }

  /** Sends a request, treating a missing answer or a closed context as a refusal. */
  private async request(request: PassiveContentRequest): Promise<PassiveSessionReply> {
    if (this.signal.aborted) {
      return { capture: 'none', queued: false }
    }
    try {
      return (await this.send(request)) ?? { capture: 'none', queued: false }
    } catch {
      return { capture: 'none', queued: false }
    }
  }

  /** Applies the background's decision: stop everything, or run dwell and maybe images. */
  private apply(grant: PassiveGrant) {
    if (this.signal.aborted || grant.capture === 'none') {
      this.idle()
      return
    }
    const wasIdle = this.sessionId === null
    this.sessionId = grant.sessionId
    this.mode = grant.capture
    const isActive = this.isPageActive()
    if (wasIdle) {
      this.dwell.restart()
    }
    this.dwell.setActive(isActive)
    if (this.mode === 'pages-and-images') {
      this.images.start(isActive)
    } else {
      this.images.stop()
    }
  }

  /** Stops dwell counting, image watching and every read in flight. */
  private idle() {
    this.sessionId = null
    this.mode = 'none'
    // Ending the session lets a later resume pick up any newly saved thresholds.
    this.needsRouteThresholds = true
    this.dwell.stop()
    this.images.stop()
    this.routeWork.abort()
    this.routeWork = new AbortController()
  }

  /** Starts over on a new route and asks the background about the new URL. */
  private changeRoute() {
    this.routeGeneration += 1
    this.needsRouteThresholds = true
    this.routeWork.abort()
    this.routeWork = new AbortController()
    this.imagesThisRoute = 0
    this.dwell.restart()
    this.images.reset()
    // Nothing counts until the background has checked the new URL.
    this.dwell.setActive(false)
    this.images.setActive(false)
    void this.check()
  }

  /** Pauses or resumes work when the page is shown, hidden, focused or blurred. */
  private updateActivity() {
    const isActive = this.isPageActive()
    this.dwell.setActive(isActive && this.mode !== 'none')
    this.images.setActive(isActive)
    if (isActive && !this.wasActive) {
      // Coming back to the page re-checks it, since settings may have changed meanwhile.
      void this.check()
    }
    this.wasActive = isActive
  }

  /** Pauses dwell counting and image waits until the page is active again. */
  private pause() {
    this.dwell.setActive(false)
    this.images.setActive(false)
    this.wasActive = false
  }

  /** The page is active while it is visible and its window has focus. */
  private isPageActive(): boolean {
    return this.win.document.visibilityState === 'visible' && this.win.document.hasFocus()
  }

  /** Extracts the route's readable content once the dwell time is reached and sends it. */
  private async captureRoute() {
    const sessionId = this.sessionId
    const work = this.routeWork.signal
    if (sessionId === null || this.mode === 'none') {
      return
    }
    const url = this.win.location.href
    let page: ReturnType<typeof extractReadablePage>
    try {
      page = extractReadablePage(this.win.document)
    } catch {
      page = {
        title: readPageTitle(this.win.document),
        canonicalHref: findCanonicalHref(this.win.document),
        readableMarkdown: null,
      }
    }
    if (work.aborted || sessionId !== this.sessionId) {
      return
    }
    const reply = await this.request({
      type: 'passive/page',
      sessionId,
      url,
      canonicalUrl: page.canonicalHref,
      title: page.title,
      readableMarkdown: page.readableMarkdown,
    })
    this.applyCaptureReply(reply, work)
  }

  /**
   * Applies a `passive/page` or `passive/image` reply. A reply that arrives after its route
   * ended can still stop the observer, but it cannot resume work on the new route before that
   * route's own check answers.
   */
  private applyCaptureReply(reply: PassiveSessionReply, work: AbortSignal) {
    if (work.aborted && reply.capture !== 'none') {
      return
    }
    this.apply(reply)
  }

  /** Reads and sends seen images one at a time, up to the route's `maxImagesPerRoute`. */
  private queueImage(image: HTMLImageElement) {
    if (
      this.mode !== 'pages-and-images' ||
      this.imagesThisRoute >= this.activeThresholds.maxImagesPerRoute
    ) {
      return
    }
    this.imagesThisRoute += 1
    const work = this.routeWork.signal
    const src = image.currentSrc || image.src
    this.imageReads = this.imageReads.then(() => this.sendImage(src, work))
  }

  /** Reads one image's bytes as the page would and sends them to the background. */
  private async sendImage(src: string, work: AbortSignal) {
    const sessionId = this.sessionId
    if (work.aborted || sessionId === null || this.mode !== 'pages-and-images') {
      return
    }
    const pageUrl = this.win.location.href
    const read = await readImageBytes(src, pageUrl, work)
    // The background may have stopped images, or the whole session, during the read.
    if (
      read === null ||
      work.aborted ||
      sessionId !== this.sessionId ||
      this.mode !== 'pages-and-images'
    ) {
      return
    }
    const reply = await this.request({
      type: 'passive/image',
      sessionId,
      pageUrl,
      canonicalPageUrl: findCanonicalHref(this.win.document),
      title: readPageTitle(this.win.document),
      imageUrl: read.imageUrl,
      bytes: encodeBase64(read.bytes),
    })
    this.applyCaptureReply(reply, work)
  }
}
