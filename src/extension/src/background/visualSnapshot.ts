import { browser } from 'wxt/browser'
import { maxVisualSnapshotBytes } from '@/lib/vaultCapture'
import type { PageMeasurements, ScrollPosition, VaultSaveProblem } from '@/lib/vaultCapture'

/**
 * Full-page screenshots for `Vault` saves while the owner has visual snapshots turned on.
 *
 * Browsers differ here, so there are two ways to take one:
 * - `document-rect` (Firefox): one `tabs.captureVisibleTab` call with a `rect` covering the
 *   whole document, which Firefox draws without scrolling the page.
 * - `stitched` (Chrome and Edge): Chromium captures only what is on screen, so the page is
 *   scrolled tile by tile, each tile captured within the browser's two-calls-per-second quota,
 *   and the tiles are drawn onto one canvas. The owner's scroll position is restored at the end,
 *   whatever happens. Fixed and sticky elements, such as headers, appear in every tile, and
 *   content that only loads or animates on scroll may be missing or caught mid-change.
 *
 * Either way the result is a full page or nothing: a page over the size limits, a tab that
 * changes, or a browser that refuses the capture fails the save rather than storing a cropped
 * screenshot.
 */

/** Widest page captured, in CSS pixels. */
export const maxScreenshotCssWidth = 8_192
/** Tallest page captured, in CSS pixels. */
export const maxScreenshotCssHeight = 16_384
/** Most viewport tiles in one stitched screenshot. */
export const maxScreenshotTiles = 48
/** Largest output image, in pixels; bigger pages are drawn at a smaller scale. */
const maxOutputPixels = 32 * 1024 * 1024
/** Longest side Chromium and Firefox canvases accept. */
const maxCanvasSide = 32_767
/** Spacing between captures, above Chromium's `MAX_CAPTURE_VISIBLE_TAB_CALLS_PER_SECOND` of 2. */
export const captureIntervalMs = 600
/** Time allowed for the whole screenshot. */
const screenshotDeadlineMs = 90_000

/** How the browser can take a full-page screenshot. */
export type ScreenshotMode = 'document-rect' | 'stitched'

/** The tab and document being saved, as checked when the save started. */
export interface ScreenshotTarget {
  tabId: number
  windowId: number
  url: string
}

/** Commands to the Vault content script in the target document. Each resolves null on failure. */
export interface ScreenshotPage {
  measure(): Promise<PageMeasurements | null>
  scrollTo(x: number, y: number): Promise<ScrollPosition | null>
  restoreScroll(): Promise<void>
}

/** Draws captured images onto one output image and encodes it. */
export interface ScreenshotCanvas {
  /**
   * Draws a captured PNG data URL. The capture covers a window `windowWidth` CSS pixels wide,
   * of which the top-left `width` by `height` CSS pixels are drawn at `x`, `y` on the page.
   */
  draw(
    dataUrl: string,
    area: { x: number; y: number; width: number; height: number; windowWidth: number },
  ): Promise<void>
  /** Encodes the output as WebP (or PNG where WebP encoding is missing) within `maxBytes`. */
  encode(maxBytes: number): Promise<Uint8Array | null>
}

/** Creates the output canvas for a page of `width` by `height` CSS pixels at `scale`. */
export type ScreenshotCanvasFactory = (
  width: number,
  height: number,
  scale: number,
) => ScreenshotCanvas

/** Dependencies of a screenshot. Tests pass a fake canvas, clock and sleep. */
export interface ScreenshotOptions {
  mode: ScreenshotMode
  createCanvas?: ScreenshotCanvasFactory
  now?: () => number
  sleep?: (ms: number) => Promise<void>
}

/** A finished screenshot, or why there is none. */
export type ScreenshotResult =
  | { ok: true; bytes: Uint8Array }
  | {
      ok: false
      problem: Extract<
        VaultSaveProblem,
        'page-changed' | 'screenshot-unavailable' | 'screenshot-too-large'
      >
    }

/** The mode this build's browser supports. */
export function browserScreenshotMode(): ScreenshotMode {
  return import.meta.env.FIREFOX ? 'document-rect' : 'stitched'
}

/** Takes a full-page screenshot of the target document. */
export async function captureFullPage(
  target: ScreenshotTarget,
  page: ScreenshotPage,
  options: ScreenshotOptions,
): Promise<ScreenshotResult> {
  const createCanvas = options.createCanvas ?? createOffscreenCanvas
  const now = options.now ?? Date.now
  const sleep = options.sleep ?? ((ms: number) => new Promise((resolve) => setTimeout(resolve, ms)))
  const measured = await page.measure()
  if (measured === null || measured.url !== target.url) {
    return { ok: false, problem: 'page-changed' }
  }
  const width = Math.ceil(measured.scrollWidth)
  const height = Math.ceil(measured.scrollHeight)
  const viewportWidth = Math.floor(measured.viewportWidth)
  const viewportHeight = Math.floor(measured.viewportHeight)
  if (viewportWidth <= 0 || viewportHeight <= 0 || width <= 0 || height <= 0) {
    return { ok: false, problem: 'screenshot-unavailable' }
  }
  const xs = tileStarts(width, viewportWidth)
  const ys = tileStarts(height, viewportHeight)
  if (
    width > maxScreenshotCssWidth ||
    height > maxScreenshotCssHeight ||
    (options.mode === 'stitched' && xs.length * ys.length > maxScreenshotTiles)
  ) {
    return { ok: false, problem: 'screenshot-too-large' }
  }
  const scale = Math.min(
    Math.max(1, measured.devicePixelRatio),
    Math.sqrt(maxOutputPixels / (width * height)),
    maxCanvasSide / Math.max(width, height),
  )
  let canvas: ScreenshotCanvas
  try {
    canvas = createCanvas(width, height, scale)
  } catch {
    return { ok: false, problem: 'screenshot-unavailable' }
  }

  if (options.mode === 'document-rect') {
    if (!(await isStillTarget(target))) {
      return { ok: false, problem: 'page-changed' }
    }
    const dataUrl = await captureVisible(target.windowId, {
      format: 'png',
      rect: { x: 0, y: 0, width, height },
      scale,
    })
    if (dataUrl === null) {
      return { ok: false, problem: 'screenshot-unavailable' }
    }
    if (!(await isStillTarget(target))) {
      return { ok: false, problem: 'page-changed' }
    }
    return finish(canvas, dataUrl, { x: 0, y: 0, width, height, windowWidth: width })
  }

  const startedAt = now()
  let lastCaptureAt = Number.NEGATIVE_INFINITY
  try {
    for (const y of ys) {
      for (const x of xs) {
        if (now() - startedAt > screenshotDeadlineMs) {
          return { ok: false, problem: 'screenshot-unavailable' }
        }
        // The scroll command goes to the same document, so a navigation fails it.
        const position = await page.scrollTo(x, y)
        if (position === null || position.url !== target.url) {
          return { ok: false, problem: 'page-changed' }
        }
        const wait = lastCaptureAt + captureIntervalMs - now()
        if (wait > 0) {
          await sleep(wait)
        }
        // The capture shows the window's active tab, so the target must still be that tab.
        if (!(await isStillTarget(target))) {
          return { ok: false, problem: 'page-changed' }
        }
        lastCaptureAt = now()
        const dataUrl = await captureVisible(target.windowId, { format: 'png' })
        if (dataUrl === null) {
          return { ok: false, problem: 'screenshot-unavailable' }
        }
        if (!(await isStillTarget(target))) {
          return { ok: false, problem: 'page-changed' }
        }
        try {
          await canvas.draw(dataUrl, {
            x: position.scrollX,
            y: position.scrollY,
            width: viewportWidth,
            height: viewportHeight,
            windowWidth: measured.windowWidth,
          })
        } catch {
          return { ok: false, problem: 'screenshot-unavailable' }
        }
      }
    }
  } finally {
    await page.restoreScroll()
  }
  try {
    const bytes = await canvas.encode(maxVisualSnapshotBytes)
    return bytes === null ? { ok: false, problem: 'screenshot-too-large' } : { ok: true, bytes }
  } catch {
    return { ok: false, problem: 'screenshot-unavailable' }
  }
}

/** Draws a single whole-document capture and encodes it. */
async function finish(
  canvas: ScreenshotCanvas,
  dataUrl: string,
  area: Parameters<ScreenshotCanvas['draw']>[1],
): Promise<ScreenshotResult> {
  try {
    await canvas.draw(dataUrl, area)
    const bytes = await canvas.encode(maxVisualSnapshotBytes)
    return bytes === null ? { ok: false, problem: 'screenshot-too-large' } : { ok: true, bytes }
  } catch {
    return { ok: false, problem: 'screenshot-unavailable' }
  }
}

/** Tile start positions covering `total` in steps of `step`; the last tile ends at the edge. */
export function tileStarts(total: number, step: number): number[] {
  const starts: number[] = []
  for (let start = 0; start + step < total; start += step) {
    starts.push(start)
  }
  starts.push(Math.max(0, total - step))
  return [...new Set(starts)]
}

/**
 * Whether the tab is still the window's active tab at the same address and still not private,
 * so a capture of the window shows the document being saved.
 */
async function isStillTarget(target: ScreenshotTarget): Promise<boolean> {
  try {
    const tab = await browser.tabs.get(target.tabId)
    return (
      tab?.active === true &&
      tab.windowId === target.windowId &&
      tab.url === target.url &&
      tab.incognito === false
    )
  } catch {
    return false
  }
}

/** Captures the window's visible tab, or returns null when the browser refuses. */
async function captureVisible(
  windowId: number,
  options: {
    format: 'png'
    rect?: { x: number; y: number; width: number; height: number }
    scale?: number
  },
): Promise<string | null> {
  try {
    // `rect` and `scale` are Firefox's `ImageDetails` extensions; Chromium types lack them.
    const dataUrl = await browser.tabs.captureVisibleTab(windowId, options as { format: 'png' })
    return typeof dataUrl === 'string' && dataUrl.startsWith('data:image/') ? dataUrl : null
  } catch {
    return null
  }
}

/** The output canvas on `OffscreenCanvas`, which both MV3 service workers and Firefox offer. */
function createOffscreenCanvas(width: number, height: number, scale: number): ScreenshotCanvas {
  const canvas = new OffscreenCanvas(Math.round(width * scale), Math.round(height * scale))
  const context = canvas.getContext('2d')
  if (context === null) {
    throw new Error('2D canvas unavailable')
  }
  context.fillStyle = '#fff'
  context.fillRect(0, 0, canvas.width, canvas.height)
  return {
    async draw(dataUrl, area) {
      const bitmap = await createImageBitmap(await (await fetch(dataUrl)).blob())
      try {
        // The capture's pixels per CSS pixel, which includes the device pixel ratio and zoom.
        const captured = bitmap.width / area.windowWidth
        context.drawImage(
          bitmap,
          0,
          0,
          Math.min(bitmap.width, area.width * captured),
          Math.min(bitmap.height, area.height * captured),
          area.x * scale,
          area.y * scale,
          area.width * scale,
          area.height * scale,
        )
      } finally {
        bitmap.close()
      }
    },
    async encode(maxBytes) {
      for (const quality of [0.9, 0.75, 0.6]) {
        const blob = await canvas.convertToBlob({ type: 'image/webp', quality })
        if (blob.size <= maxBytes) {
          return new Uint8Array(await blob.arrayBuffer())
        }
        if (blob.type !== 'image/webp') {
          // PNG fallback ignores quality, so trying again cannot make it smaller.
          return null
        }
      }
      return null
    },
  }
}
