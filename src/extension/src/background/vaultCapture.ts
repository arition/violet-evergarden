import { browser } from 'wxt/browser'
import type { Browser } from 'wxt/browser'
import { decodeBase64, encodeBase64 } from '@/lib/base64'
import { preflightRoute } from '@/lib/captureContract'
import type { PreflightResult, QueuedCapture } from '@/lib/captureContract'
import { sanitizeCaptureUrl, selectCanonicalPageUrl } from '@/lib/captureUrl'
import { maxPageTitleChars, maxPassiveImageBytes } from '@/lib/passiveObservation'
import { describeVaultProblem } from '@/lib/statusText'
import {
  checkExplicitSaveTab,
  isImageReadReply,
  isPageMeasurements,
  isPageSnapshotReply,
  isScrollPosition,
  saveImageMenuId,
} from '@/lib/vaultCapture'
import type {
  VaultContentCommand,
  VaultPageSaveRequest,
  VaultSaveProblem,
  VaultSaveReply,
} from '@/lib/vaultCapture'
import { loadConnection } from './deviceConnection'
import type { DeviceConnection } from './deviceConnection'
import { inspectImageBytes } from './imageBytes'
import { postToServer } from './serverApi'
import { browserScreenshotMode, captureFullPage } from './visualSnapshot'
import type { ScreenshotOptions, ScreenshotPage } from './visualSnapshot'

/** Built content script that serializes pages and reads selected images, injected per click. */
export const vaultContentScript = '/content-scripts/vault.js'

/** Last screenshot setting the server reported, for saves made while it cannot be reached. */
const visualSettingKey = 'violet:visualSnapshots'
const preflightTimeoutMs = 10_000
/** Longest `srcUrl` accepted from a context menu click: a 16 MiB image as a `data:` URL. */
const maxSourceUrlChars = Math.ceil(maxPassiveImageBytes / 3) * 4 + 256

/** The part of the background service that explicit saves use. */
export interface VaultCaptureGate {
  queueCapture(capture: QueuedCapture): Promise<{ ok: true } | { ok: false; reason: string }>
}

/** Dependencies of explicit saves. Tests pass a fake screenshot canvas and clock. */
export interface VaultCaptureOptions {
  screenshot?: Partial<ScreenshotOptions>
}

/**
 * Explicit `Vault` saves: the popup's **Save to Vault** and the context menu's **Save Image to
 * Vault**.
 *
 * Each save is bound to the tab the owner acted on and to the address shown when they acted.
 * The background checks that tab again before it injects anything, after the page answered and
 * right before the capture enters the outbox. Private windows, non-web pages and the Violet
 * server's own pages are refused; passive capture's rules do not apply. Saves go through the
 * same outbox, pairing binding and server origin as every other capture.
 */
export class VaultCapture {
  private readonly gate: VaultCaptureGate
  private readonly screenshot: Partial<ScreenshotOptions>

  constructor(gate: VaultCaptureGate, options: VaultCaptureOptions = {}) {
    this.gate = gate
    this.screenshot = options.screenshot ?? {}
  }

  /**
   * Saves the tab the popup showed: its readable content, a single-file HTML snapshot, the
   * owner's tags and notes, and a full-page screenshot when the server asks for one.
   */
  async savePage(request: VaultPageSaveRequest): Promise<VaultSaveReply> {
    const connection = await loadConnection()
    if (connection === null) {
      return failed('not-connected')
    }
    const tags = [...new Set(request.tags.map((tag) => tag.trim()).filter((tag) => tag !== ''))]
    const notes = request.notes.trim()
    const tab = await readTab(request.tabId)
    if (tab === null || tab.url !== request.url || tab.active !== true) {
      return failed('page-changed')
    }
    const allowed = checkExplicitSaveTab(tab, connection.serverOrigin)
    if (!allowed.ok) {
      return failed(allowed.problem)
    }
    const pageUrl = sanitizeCaptureUrl(allowed.url)
    if (pageUrl === null) {
      return failed('unsupported-page')
    }
    const wantsScreenshot = await readVisualSnapshotSetting(connection)
    const frame = await injectVaultScript(request.tabId, 0)
    if (frame === null) {
      return failed('page-unavailable')
    }
    const snapshot = await sendCommand(frame, { type: 'vault/snapshot-page' })
    if (!isPageSnapshotReply(snapshot)) {
      return failed('page-unavailable')
    }
    if (snapshot.url !== request.url) {
      return failed('page-changed')
    }
    if (snapshot.html === null) {
      return failed('page-too-large')
    }

    let visualSnapshot: string | null = null
    if (wantsScreenshot) {
      const result = await captureFullPage(
        { tabId: request.tabId, windowId: tab.windowId, url: request.url },
        screenshotPage(frame),
        { mode: browserScreenshotMode(), ...this.screenshot },
      )
      if (!result.ok) {
        return failed(result.problem)
      }
      visualSnapshot = encodeBase64(result.bytes)
    }

    // The last check before the outbox: the same tab, still at the same address.
    const current = await readTab(request.tabId)
    if (current === null || current.url !== request.url || current.incognito !== false) {
      return failed('page-changed')
    }
    const queued = await this.gate.queueCapture({
      kind: 'webpage',
      request: {
        tier: 'Vault',
        url: pageUrl,
        canonicalUrl: selectCanonicalPageUrl(allowed.url, snapshot.canonicalHref),
        title: snapshot.title,
        readableMarkdown: snapshot.readableMarkdown,
        htmlSnapshot: snapshot.html,
        visualSnapshot,
        tags: tags.length === 0 ? null : tags,
        notes: notes === '' ? null : notes,
      },
    })
    return queued.ok ? { ok: true, withScreenshot: visualSnapshot !== null } : outboxProblem(queued)
  }

  /**
   * Saves the image the owner right-clicked, with the page's address and title. The image is
   * read in its own frame the way that page could read it; one the page cannot read, such as a
   * cross-origin image without CORS, is reported as unreadable rather than fetched another way.
   */
  async saveImage(
    info: Browser.contextMenus.OnClickData,
    tab: Browser.tabs.Tab | undefined,
  ): Promise<VaultSaveReply> {
    const connection = await loadConnection()
    if (connection === null) {
      return failed('not-connected')
    }
    const tabId = tab?.id
    const srcUrl = info.srcUrl
    const frameId = info.frameId ?? 0
    if (
      tabId === undefined ||
      info.menuItemId !== saveImageMenuId ||
      info.mediaType !== 'image' ||
      typeof srcUrl !== 'string' ||
      srcUrl === '' ||
      srcUrl.length > maxSourceUrlChars ||
      !Number.isInteger(frameId) ||
      frameId < 0
    ) {
      return failed('image-unreadable')
    }
    // The browser's current record of the tab, which must still show the clicked page.
    const current = await readTab(tabId)
    if (current === null || current.url !== info.pageUrl) {
      return failed('page-changed')
    }
    const allowed = checkExplicitSaveTab(current, connection.serverOrigin)
    if (!allowed.ok) {
      return failed(allowed.problem)
    }
    const frameUrl = frameId === 0 ? info.pageUrl : info.frameUrl
    const frame = await injectVaultScript(tabId, frameId)
    if (frame === null || frameUrl === undefined) {
      return failed('page-unavailable')
    }
    const read = await sendCommand(frame, { type: 'vault/read-image', srcUrl })
    if (!isImageReadReply(read)) {
      return failed('page-unavailable')
    }
    if (read.frameUrl !== frameUrl) {
      return failed('page-changed')
    }
    const bytes = read.bytes === null ? null : decodeBase64(read.bytes)
    if (bytes === null || bytes.length === 0) {
      return failed('image-unreadable')
    }
    const image = bytes.length > maxPassiveImageBytes ? null : await inspectImageBytes(bytes)
    if (image === null) {
      return failed('image-unsupported')
    }
    const sourcePageUrl = selectCanonicalPageUrl(
      allowed.url,
      frameId === 0 ? read.canonicalHref : null,
    )
    const latest = await readTab(tabId)
    if (latest === null || latest.url !== info.pageUrl || latest.incognito !== false) {
      return failed('page-changed')
    }
    const queued = await this.gate.queueCapture({
      kind: 'image',
      request: {
        tier: 'Vault',
        sha256: image.sha256,
        bytes: read.bytes,
        url: read.imageUrl === null ? null : sanitizeCaptureUrl(read.imageUrl),
        sourcePageUrl,
        title: latest.title?.replaceAll('\0', '').trim().slice(0, maxPageTitleChars) || null,
      },
    })
    return queued.ok ? { ok: true, withScreenshot: false } : outboxProblem(queued)
  }
}

/** Registers **Save Image to Vault** for images on web pages, replacing any earlier copy. */
export async function createSaveImageMenu() {
  try {
    await browser.contextMenus.removeAll()
    browser.contextMenus.create({
      id: saveImageMenuId,
      title: 'Save Image to Vault',
      contexts: ['image'],
      documentUrlPatterns: ['http://*/*', 'https://*/*'],
    })
  } catch {
    // A browser without context menus simply has no image action.
  }
}

/**
 * Shows the outcome of an image save on the toolbar button of the tab it came from: a check
 * mark or `!` badge, and a tooltip that names the problem. The browser clears both when the tab
 * navigates.
 */
export async function showImageSaveResult(tabId: number | undefined, reply: VaultSaveReply) {
  if (tabId === undefined) {
    return
  }
  // MV3 has `action`; Firefox's MV2 build has `browserAction` with the same methods.
  const action =
    browser.action ??
    (browser as unknown as { browserAction?: typeof browser.action }).browserAction
  if (action === undefined) {
    return
  }
  const title = reply.ok
    ? 'Violet Evergarden: image queued for Vault'
    : `Violet Evergarden: image not saved. ${describeVaultProblem(reply.problem)}`
  try {
    await action.setBadgeBackgroundColor({ tabId, color: reply.ok ? '#6d28d9' : '#b91c1c' })
    await action.setBadgeText({ tabId, text: reply.ok ? '✓' : '!' })
    await action.setTitle({ tabId, title })
  } catch {
    // The tab closed in the meantime.
  }
}

/** A failed save. */
function failed(problem: VaultSaveProblem): VaultSaveReply {
  return { ok: false, problem }
}

/** Maps an outbox refusal to the owner-facing problem. */
function outboxProblem(result: { ok: false; reason: string }): VaultSaveReply {
  switch (result.reason) {
    case 'not-connected':
      return failed('not-connected')
    case 'too-large':
      return failed('capture-too-large')
    default:
      return failed('outbox-full')
  }
}

/** The browser's record of a tab, or null when it is gone. */
async function readTab(tabId: number): Promise<Browser.tabs.Tab | null> {
  try {
    return (await browser.tabs.get(tabId)) ?? null
  } catch {
    return null
  }
}

/** A frame the Vault script runs in. `documentId` is Chromium's ID for that exact document. */
interface VaultFrame {
  tabId: number
  frameId: number
  documentId: string | undefined
}

/** Injects the Vault script into one frame, or returns null when the browser refuses or the script throws. */
async function injectVaultScript(tabId: number, frameId: number): Promise<VaultFrame | null> {
  try {
    const [result] = await browser.scripting.executeScript({
      target: { tabId, frameIds: [frameId] },
      files: [vaultContentScript],
    })
    if (result === undefined || 'error' in result) {
      return null
    }
    return { tabId, frameId, documentId: result.documentId }
  } catch {
    return null
  }
}

/**
 * Sends a command to the Vault script in a frame. In Chromium the message is addressed to the
 * document the script was injected into, so it fails if the frame navigated since.
 */
async function sendCommand(frame: VaultFrame, command: VaultContentCommand): Promise<unknown> {
  const options: Browser.tabs.MessageSendOptions = { frameId: frame.frameId }
  if (frame.documentId !== undefined) {
    options.documentId = frame.documentId
  }
  try {
    return await browser.tabs.sendMessage(frame.tabId, command, options)
  } catch {
    return null
  }
}

/** The screenshot's view of the page, through the Vault script in the top frame. */
function screenshotPage(frame: VaultFrame): ScreenshotPage {
  return {
    async measure() {
      const reply = await sendCommand(frame, { type: 'vault/measure-page' })
      return isPageMeasurements(reply) ? reply : null
    },
    async scrollTo(x, y) {
      const reply = await sendCommand(frame, { type: 'vault/scroll-to', x, y })
      return isScrollPosition(reply) ? reply : null
    },
    async restoreScroll() {
      await sendCommand(frame, { type: 'vault/restore-scroll' })
    },
  }
}

/**
 * Asks the server whether Vault saves need a screenshot, with an empty preflight. The answer is
 * remembered per pairing, so a save made while the server is unreachable follows the last known
 * setting; with no answer yet, the save goes without one, and the server holds it back as a
 * conflict if the setting turns out to be on.
 */
async function readVisualSnapshotSetting(connection: DeviceConnection): Promise<boolean> {
  const result = await postToServer<PreflightResult>(connection.serverOrigin, preflightRoute, {
    body: '{}',
    token: connection.token,
    readBody: true,
    timeoutMs: preflightTimeoutMs,
  })
  if (
    result.kind === 'response' &&
    result.status === 200 &&
    typeof result.body?.visualSnapshotsEnabled === 'boolean'
  ) {
    const enabled = result.body.visualSnapshotsEnabled
    await browser.storage.local.set({
      [visualSettingKey]: { pairingId: connection.pairingId, enabled },
    })
    return enabled
  }
  const stored: unknown = (await browser.storage.local.get(visualSettingKey))[visualSettingKey]
  if (typeof stored === 'object' && stored !== null) {
    const record = stored as { pairingId?: unknown; enabled?: unknown }
    if (record.pairingId === connection.pairingId && typeof record.enabled === 'boolean') {
      return record.enabled
    }
  }
  return false
}
