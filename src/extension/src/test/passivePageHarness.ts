import { vi } from 'vitest'
import { browser } from 'wxt/browser'
import type { Browser } from 'wxt/browser'
import { fakeBrowser } from 'wxt/testing/fake-browser'
import type { BackgroundService } from '@/background/backgroundService'
import { PassiveObserver } from '@/content/passiveObserver'

/**
 * Stand-in for `IntersectionObserver`, which jsdom lacks. Tests report how much of an element
 * is in view with `PassivePageHarness.showImage`.
 */
export class FakeIntersectionObserver {
  static readonly instances = new Set<FakeIntersectionObserver>()
  /**
   * Normalized `threshold` values as exposed by browsers: sorted in ascending order, defaulting
   * to `[0]` when omitted or empty.
   */
  readonly thresholds: readonly number[]
  private readonly callback: IntersectionObserverCallback
  private readonly observed = new Set<Element>()

  constructor(callback: IntersectionObserverCallback, options?: IntersectionObserverInit) {
    this.callback = callback
    const rawThreshold = options?.threshold ?? 0
    const thresholds = Array.isArray(rawThreshold) ? [...rawThreshold] : [rawThreshold]
    this.thresholds = thresholds.length === 0 ? [0] : thresholds.sort((a, b) => a - b)
    FakeIntersectionObserver.instances.add(this)
  }

  observe(target: Element) {
    this.observed.add(target)
  }

  unobserve(target: Element) {
    this.observed.delete(target)
  }

  disconnect() {
    this.observed.clear()
    FakeIntersectionObserver.instances.delete(this)
  }

  takeRecords(): IntersectionObserverEntry[] {
    return []
  }

  /** Delivers an entry for a watched element with this share of its area in view. */
  report(target: Element, ratio: number) {
    if (!this.observed.has(target)) {
      return
    }
    const entry = {
      target,
      isIntersecting: ratio > 0,
      intersectionRatio: ratio,
    } as IntersectionObserverEntry
    this.callback([entry], this as unknown as IntersectionObserver)
  }
}

/**
 * Runs the real passive observer in the jsdom page against a real background service.
 *
 * It plays the browser's part: a focused window with one active tab showing the jsdom page,
 * `scripting.executeScript` starting the observer, runtime messages carrying the sender the
 * browser would attach, and `tabs.sendMessage` reaching the observer. Tests call the background
 * methods the browser's tab events would trigger. Use fake timers for `setTimeout`,
 * `setInterval` and `Date`, and leave `setImmediate` real for IndexedDB.
 */
export class PassivePageHarness {
  readonly service: BackgroundService
  tabId = -1
  windowId = -1
  /** How many times the background injected the observer script. */
  injections = 0
  /** Frame and document the browser reports for the observer's messages. */
  frameId = 0
  documentId: string | undefined = 'document-1'
  private observer: PassiveObserver | null = null
  private documentUrl = location.href
  private observerStop: AbortController | null = null
  private isFocused = true
  private visibility: DocumentVisibilityState = 'visible'

  constructor(service: BackgroundService) {
    this.service = service
    vi.stubGlobal('IntersectionObserver', FakeIntersectionObserver)
    vi.spyOn(document, 'hasFocus').mockImplementation(() => this.isFocused)
    Object.defineProperty(document, 'visibilityState', {
      configurable: true,
      get: () => this.visibility,
    })
    // The browser's own view of window focus follows the page's focus in these tests.
    const getWindow = fakeBrowser.windows.get.bind(fakeBrowser.windows)
    vi.spyOn(fakeBrowser.windows, 'get').mockImplementation((async (windowId: number) => {
      const found = await getWindow(windowId)
      return found === undefined ? undefined : { ...found, focused: this.isFocused }
    }) as never)
    vi.spyOn(fakeBrowser.windows, 'getLastFocused').mockImplementation((async () =>
      fakeBrowser.windows.get(this.windowId)) as never)
    vi.spyOn(fakeBrowser.scripting, 'executeScript').mockImplementation((async () => {
      this.injections += 1
      this.startObserver()
      return []
    }) as never)
    vi.spyOn(fakeBrowser.tabs, 'sendMessage').mockImplementation((async (
      _tabId: number,
      message: unknown,
    ) => {
      if (this.observer === null) {
        throw new Error('Could not establish connection. Receiving end does not exist.')
      }
      return this.observer.handleCommand(message as never)
    }) as never)
  }

  /** Opens the jsdom page's URL in a new focused window as its active, loaded tab. */
  async openTab(options: { url?: string; incognito?: boolean } = {}) {
    const browserWindow = await fakeBrowser.windows.create({ focused: true })
    this.windowId = browserWindow?.id ?? -1
    const tab = await fakeBrowser.tabs.create({
      url: options.url ?? location.href,
      active: true,
      windowId: this.windowId,
    })
    this.tabId = tab.id ?? -1
    await this.updateTab({ status: 'complete', incognito: options.incognito ?? false })
  }

  /** Changes the browser's record of the tab, without firing the background's tab listeners. */
  async updateTab(change: Partial<Browser.tabs.Tab>) {
    await fakeBrowser.tabs.update(this.tabId, change as Browser.tabs.UpdateProperties)
  }

  /** Lets the background check the tab, as it does when the tab is activated or loaded. */
  observeTab() {
    return this.service.passiveTabs.observeTab(this.tabId)
  }

  /** Moves the page to another route with the History API, as a single-page app does. */
  async navigate(path: string) {
    history.pushState(null, '', path)
    await this.updateTab({ url: location.href })
  }

  /** Shows or hides the page, as switching tabs does. */
  setVisibility(visibility: DocumentVisibilityState) {
    this.visibility = visibility
    document.dispatchEvent(new Event('visibilitychange'))
  }

  /** Focuses or blurs the browser window. */
  setFocused(isFocused: boolean) {
    this.isFocused = isFocused
    window.dispatchEvent(new Event(isFocused ? 'focus' : 'blur'))
  }

  /** Stops the observer, as when its document unloads or the extension reloads. */
  unloadObserver() {
    this.observerStop?.abort()
    this.observer = null
  }

  /** Adds an `<img>` with the given file and on-screen sizes to the page. */
  addImage(src: string, natural: [number, number], rendered: [number, number] = natural) {
    const image = document.createElement('img')
    image.src = src
    Object.defineProperty(image, 'naturalWidth', { configurable: true, value: natural[0] })
    Object.defineProperty(image, 'naturalHeight', { configurable: true, value: natural[1] })
    image.getBoundingClientRect = () => new DOMRect(0, 0, rendered[0], rendered[1])
    document.body.append(image)
    return image
  }

  /** Reports to every live intersection observer how much of an image is in view. */
  showImage(image: HTMLImageElement, ratio: number) {
    for (const observer of FakeIntersectionObserver.instances) {
      observer.report(image, ratio)
    }
  }

  /** The sender the browser attaches to the observer's runtime messages. */
  private sender(): Browser.runtime.MessageSender {
    return {
      id: browser.runtime.id,
      tab: { id: this.tabId } as Browser.tabs.Tab,
      frameId: this.frameId,
      documentId: this.documentId,
      // Like Chromium, the sender URL stays the one the document loaded with.
      url: this.documentUrl,
    }
  }

  /** Starts a fresh observer in the page, replacing any earlier one as WXT does. */
  private startObserver() {
    this.unloadObserver()
    this.documentUrl = location.href
    const stop = new AbortController()
    this.observerStop = stop
    this.observer = new PassiveObserver({
      window,
      signal: stop.signal,
      send: (request) => this.service.passiveTabs.handleRequest(request, this.sender()),
      now: () => Date.now(),
    })
    void this.observer.start()
  }
}

/**
 * Lets IndexedDB, message replies and uploads finish. Those wait on real `setImmediate` tasks
 * that fake timers do not run.
 */
export async function settleBackground(rounds = 30) {
  for (let round = 0; round < rounds; round += 1) {
    await new Promise((resolve) => setImmediate(resolve))
  }
}
