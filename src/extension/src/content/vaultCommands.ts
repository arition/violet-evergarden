import { encodeBase64 } from '@/lib/base64'
import type {
  ImageReadReply,
  PageMeasurements,
  PageSnapshotReply,
  ScrollPosition,
  VaultContentCommand,
} from '@/lib/vaultCapture'
import { readImageBytes } from './imageReader'
import { serializePageSnapshot } from './pageSnapshot'
import { extractReadablePage, findCanonicalHref } from './readablePage'

/**
 * Content side of explicit `Vault` saves, injected by the background only after the owner's
 * click, into the tab or frame that click came from. It answers the background's commands and
 * nothing else: it sends no messages of its own, reads no extension storage and holds no token.
 */
export class VaultCommands {
  private readonly win: Window
  private readonly signal: AbortSignal
  /** Where the owner had scrolled before a screenshot moved the page, until it is restored. */
  private savedScroll: { x: number; y: number } | null = null

  constructor(win: Window, signal: AbortSignal) {
    this.win = win
    this.signal = signal
  }

  /** Carries out one command and returns its reply. */
  async handle(command: VaultContentCommand): Promise<unknown> {
    switch (command.type) {
      case 'vault/snapshot-page':
        return this.snapshotPage()
      case 'vault/read-image':
        return this.readImage(command.srcUrl)
      case 'vault/measure-page':
        return this.measurePage()
      case 'vault/scroll-to':
        return this.scrollTo(command.x, command.y)
      case 'vault/restore-scroll':
        return this.restoreScroll()
    }
  }

  /** Serializes the page and extracts its readable content, as it is right now. */
  private async snapshotPage(): Promise<PageSnapshotReply> {
    const doc = this.win.document
    const url = this.win.location.href
    // Readable content first: it reads the same live page and does not wait on the network.
    const readable = extractReadablePage(doc)
    const html = await serializePageSnapshot(doc, { signal: this.signal })
    return {
      url,
      title: readable.title,
      canonicalHref: readable.canonicalHref,
      readableMarkdown: readable.readableMarkdown,
      html,
    }
  }

  /**
   * Reads the image the owner right-clicked. It must be an `<img>` in this document showing
   * exactly `srcUrl`, so the extension never fetches an address the page does not display.
   */
  private async readImage(srcUrl: string): Promise<ImageReadReply> {
    const doc = this.win.document
    const frameUrl = this.win.location.href
    const canonicalHref = findCanonicalHref(doc)
    const isShown = Array.from(doc.images).some(
      (image) => image.currentSrc === srcUrl || image.src === srcUrl,
    )
    const read = isShown ? await readImageBytes(srcUrl, frameUrl, this.signal) : null
    return {
      frameUrl,
      canonicalHref,
      bytes: read === null ? null : encodeBase64(read.bytes),
      imageUrl: read?.imageUrl ?? null,
    }
  }

  /** Reports the page and viewport size, for planning a full-page screenshot. */
  private measurePage(): PageMeasurements {
    const doc = this.win.document
    const scroller = doc.scrollingElement ?? doc.documentElement
    return {
      url: this.win.location.href,
      scrollWidth: Math.max(scroller.scrollWidth, doc.documentElement.clientWidth),
      scrollHeight: Math.max(scroller.scrollHeight, doc.documentElement.clientHeight),
      viewportWidth: doc.documentElement.clientWidth,
      viewportHeight: doc.documentElement.clientHeight,
      windowWidth: this.win.innerWidth,
      windowHeight: this.win.innerHeight,
      devicePixelRatio: this.win.devicePixelRatio,
      scrollX: this.win.scrollX,
      scrollY: this.win.scrollY,
    }
  }

  /**
   * Scrolls instantly, overriding any smooth scrolling, and waits for two frames so the
   * browser paints the new position before the background captures it.
   */
  private async scrollTo(x: number, y: number): Promise<ScrollPosition> {
    this.savedScroll ??= { x: this.win.scrollX, y: this.win.scrollY }
    this.win.scrollTo({ left: x, top: y, behavior: 'instant' })
    await this.nextFrame()
    await this.nextFrame()
    return { url: this.win.location.href, scrollX: this.win.scrollX, scrollY: this.win.scrollY }
  }

  /** Puts the page back where the owner had it. */
  private restoreScroll(): ScrollPosition {
    if (this.savedScroll !== null) {
      this.win.scrollTo({ left: this.savedScroll.x, top: this.savedScroll.y, behavior: 'instant' })
      this.savedScroll = null
    }
    return { url: this.win.location.href, scrollX: this.win.scrollX, scrollY: this.win.scrollY }
  }

  private nextFrame(): Promise<void> {
    return new Promise((resolve) => this.win.requestAnimationFrame(() => resolve()))
  }
}
