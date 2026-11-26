import { vi } from 'vitest'
import type { Browser } from 'wxt/browser'
import { fakeBrowser } from 'wxt/testing/fake-browser'
import type { ScreenshotOptions } from '@/background/visualSnapshot'
import { VaultCommands } from '@/content/vaultCommands'

/** Bytes the fake screenshot canvas encodes: a minimal WebP header. */
export const fakeScreenshotBytes = new Uint8Array([
  0x52, 0x49, 0x46, 0x46, 0x08, 0, 0, 0, 0x57, 0x45, 0x42, 0x50, 0x56, 0x50, 0x38, 0x20,
])

/** One `tabs.captureVisibleTab` call, with where the page was scrolled at that moment. */
export interface RecordedCapture {
  windowId: number
  options: unknown
  scrollX: number
  scrollY: number
  at: number
}

/**
 * Plays the browser's part for explicit Vault saves on the jsdom page: a focused window with
 * one tab showing the page, `scripting.executeScript` starting the real Vault content script
 * code, `tabs.sendMessage` reaching it only in the injected document, a scrollable page of a
 * chosen size, and `tabs.captureVisibleTab`. Screenshots use a fake canvas and a fake clock,
 * so tests see every tile drawn and every wait for the capture quota.
 */
export class VaultPageHarness {
  tabId = -1
  windowId = -1
  /** Chromium's ID of the document in the tab; changing it acts as a navigation. */
  documentId: string | undefined = 'vault-document-1'
  /** Every `executeScript` target, in order. */
  readonly injections: Array<{ tabId: number; frameIds: number[] | undefined }> = []
  /** Makes `executeScript` fail, as on pages the browser protects. */
  refuseInjection = false
  readonly captures: RecordedCapture[] = []
  /** Areas the fake canvas drew, in CSS pixels on the page. */
  readonly draws: Array<{ x: number; y: number; width: number; height: number }> = []
  /** Waits the screenshot took for the capture quota. */
  readonly sleeps: number[] = []
  /** Runs right after a capture, with how many captures there have been. */
  afterCapture: ((count: number) => Promise<void>) | null = null
  /** Fake clock for screenshots, in milliseconds. */
  clock = 0
  private commands: VaultCommands | null = null
  private scroll = { x: 0, y: 0 }
  private size = { width: 1000, height: 1000, viewportWidth: 1000, viewportHeight: 1000 }

  constructor() {
    vi.spyOn(fakeBrowser.scripting, 'executeScript').mockImplementation((async (
      injection: Browser.scripting.ScriptInjection<unknown[], unknown>,
    ) => {
      this.injections.push({
        tabId: injection.target.tabId,
        frameIds: injection.target.frameIds,
      })
      if (this.refuseInjection) {
        throw new Error('Cannot access contents of the page.')
      }
      this.commands = new VaultCommands(window, new AbortController().signal)
      return [{ frameId: injection.target.frameIds?.[0] ?? 0, documentId: this.documentId }]
    }) as never)
    vi.spyOn(fakeBrowser.tabs, 'sendMessage').mockImplementation((async (
      _tabId: number,
      message: unknown,
      options?: Browser.tabs.MessageSendOptions,
    ) => {
      if (this.commands === null || options?.documentId !== this.documentId) {
        throw new Error('Could not establish connection. Receiving end does not exist.')
      }
      // Runtime messages cross as JSON in Chromium.
      return JSON.parse(JSON.stringify((await this.commands.handle(message as never)) ?? null))
    }) as never)
    vi.spyOn(fakeBrowser.tabs, 'captureVisibleTab').mockImplementation((async (
      windowId: number,
      options: unknown,
    ) => {
      this.captures.push({
        windowId,
        options,
        scrollX: this.scroll.x,
        scrollY: this.scroll.y,
        at: this.clock,
      })
      await this.afterCapture?.(this.captures.length)
      return 'data:image/png;base64,iVBORw0KGgo='
    }) as never)
    vi.spyOn(window, 'scrollTo').mockImplementation(((options: ScrollToOptions) => {
      this.scroll = {
        x: clamp(options.left ?? 0, this.size.width - this.size.viewportWidth),
        y: clamp(options.top ?? 0, this.size.height - this.size.viewportHeight),
      }
    }) as never)
    Object.defineProperty(window, 'scrollX', { configurable: true, get: () => this.scroll.x })
    Object.defineProperty(window, 'scrollY', { configurable: true, get: () => this.scroll.y })
    const root = document.documentElement
    for (const [property, read] of [
      ['scrollWidth', () => this.size.width],
      ['scrollHeight', () => this.size.height],
      ['clientWidth', () => this.size.viewportWidth],
      ['clientHeight', () => this.size.viewportHeight],
    ] as const) {
      Object.defineProperty(root, property, { configurable: true, get: read })
    }
  }

  /** Sets the page and viewport size in CSS pixels, and where the owner has scrolled to. */
  setPage(
    size: { width: number; height: number; viewportWidth: number; viewportHeight: number },
    scroll = { x: 0, y: 0 },
  ) {
    this.size = size
    this.scroll = scroll
  }

  /** Where the page is scrolled to now. */
  get scrollPosition() {
    return { ...this.scroll }
  }

  /** Screenshot dependencies with the fake canvas and clock. */
  screenshotOptions(mode: ScreenshotOptions['mode'] = 'stitched'): Partial<ScreenshotOptions> {
    return {
      mode,
      now: () => this.clock,
      sleep: async (ms) => {
        this.sleeps.push(ms)
        this.clock += ms
      },
      createCanvas: () => ({
        draw: async (_dataUrl, area) => {
          this.draws.push({ x: area.x, y: area.y, width: area.width, height: area.height })
        },
        encode: async () => fakeScreenshotBytes,
      }),
    }
  }

  /** Opens a focused window whose active, loaded tab shows `url` (the jsdom page by default). */
  async openTab(options: { url?: string; incognito?: boolean; title?: string } = {}) {
    const browserWindow = await fakeBrowser.windows.create({ focused: true })
    this.windowId = browserWindow?.id ?? -1
    const tab = await fakeBrowser.tabs.create({
      url: options.url ?? location.href,
      active: true,
      windowId: this.windowId,
    })
    this.tabId = tab.id ?? -1
    await this.updateTab({
      status: 'complete',
      incognito: options.incognito ?? false,
      title: options.title ?? 'Synthetic gallery page',
    })
    return (await fakeBrowser.tabs.get(this.tabId))!
  }

  /** Changes the browser's record of the tab. */
  async updateTab(change: Partial<Browser.tabs.Tab>) {
    await fakeBrowser.tabs.update(this.tabId, change as Browser.tabs.UpdateProperties)
  }

  /** The browser's record of the tab. */
  async tab() {
    return (await fakeBrowser.tabs.get(this.tabId))!
  }
}

function clamp(value: number, max: number): number {
  return Math.max(0, Math.min(value, Math.max(0, max)))
}
