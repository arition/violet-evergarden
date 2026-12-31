// @vitest-environment-options {"url": "https://gallery.example.org/works/12?session=abc"}
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { Browser } from 'wxt/browser'
import { fakeBrowser } from 'wxt/testing/fake-browser'
import type { BackgroundService } from '@/background/backgroundService'
import { encodeBase64 } from '@/lib/base64'
import type { ImageCaptureRequest, WebpageCaptureRequest } from '@/lib/captureContract'
import { saveImageMenuId } from '@/lib/vaultCapture'
import type { VaultPageSaveRequest } from '@/lib/vaultCapture'
import { BackgroundHarness, otherServerOrigin, serverOrigin } from '@/test/backgroundHarness'
import { fixtureManualToken } from '@/test/fakeVioletServer'
import { fakeScreenshotBytes, VaultPageHarness } from '@/test/vaultPageHarness'
import { showImageSaveResult } from './vaultCapture'

const pageUrl = 'https://gallery.example.org/works/12?session=abc'
const savedPageUrl = 'https://gallery.example.org/works/12'
const imageUrl = 'https://gallery.example.org/media/full.png'
/** A synthetic PNG: its signature followed by filler bytes. */
const pngBytes = new Uint8Array([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, 7, 7, 7, 7])

let harness: BackgroundHarness
let page: VaultPageHarness
let service: BackgroundService

/** Starts the background with screenshots drawn on the page harness's fake canvas. */
async function startBackground(mode: 'stitched' | 'document-rect' = 'stitched') {
  service = (await harness.start({ vault: { screenshot: page.screenshotOptions(mode) } })).service
}

function saveRequest(change: Partial<VaultPageSaveRequest> = {}): VaultPageSaveRequest {
  return {
    type: 'vault/save-page',
    tabId: page.tabId,
    url: pageUrl,
    tags: [],
    notes: '',
    ...change,
  }
}

/** Waits until the server accepted `count` captures and returns their bodies. */
async function acceptedCaptures<T>(count: number): Promise<T[]> {
  await vi.waitFor(() => expect(harness.server.acceptedCaptures).toHaveLength(count))
  return harness.server.acceptedCaptures as T[]
}

async function sha256Hex(bytes: Uint8Array) {
  const digest = new Uint8Array(await crypto.subtle.digest('SHA-256', bytes as BufferSource))
  return Array.from(digest, (byte) => byte.toString(16).padStart(2, '0')).join('')
}

beforeEach(async () => {
  fakeBrowser.reset()
  harness = new BackgroundHarness()
  page = new VaultPageHarness()
  await startBackground()
  document.head.innerHTML = '<link rel="canonical" href="/works/12">'
  document.title = 'Synthetic gallery page'
  document.body.innerHTML = `
    <article><h1>Harbour at dawn</h1><p>${'A synthetic description of a painting. '.repeat(20)}</p>
    <p><input value="typed secret"></p>
    <img id="full" src="/media/full.png" alt="Painting">
    <img id="hotlinked" src="https://cdn.hotlink.example/photo.jpg" alt="Protected"></article>`
})

afterEach(() => {
  vi.restoreAllMocks()
})

describe('Save to Vault from the popup', () => {
  it('saves the shown page with a snapshot, tags and notes, even when muted for passive capture', async () => {
    await harness.pair(service)
    await service.handleRequest({
      type: 'passive/set-rule',
      domain: 'gallery.example.org',
      mode: 'block',
    })
    await page.openTab()

    const reply = await service.vault.savePage(
      saveRequest({ tags: ['harbour', ' harbour ', 'dawn'], notes: '  Saw this at the museum  ' }),
    )

    expect(reply).toEqual({ ok: true, withScreenshot: false })
    const [capture] = await acceptedCaptures<WebpageCaptureRequest>(1)
    expect(capture).toMatchObject({
      tier: 'Vault',
      url: savedPageUrl,
      canonicalUrl: savedPageUrl,
      title: 'Synthetic gallery page',
      tags: ['harbour', 'dawn'],
      notes: 'Saw this at the museum',
      visualSnapshot: null,
    })
    expect(capture?.readableMarkdown).toContain('Harbour at dawn')
    expect(capture?.htmlSnapshot).toMatch(/^<!DOCTYPE html>\n<html[\s\S]*<\/html>$/)
    expect(capture?.htmlSnapshot).toContain('Harbour at dawn')
    expect(capture?.htmlSnapshot).not.toContain('typed secret')
    expect(page.injections).toEqual([{ tabId: page.tabId, frameIds: [0] }])
    expect(page.captures).toEqual([])
  })

  it('refuses private windows, other pages, Violet itself and a tab that moved', async () => {
    expect(await service.vault.savePage(saveRequest())).toEqual({
      ok: false,
      problem: 'not-connected',
    })
    await harness.pair(service)

    await page.openTab({ incognito: true })
    expect(await service.vault.savePage(saveRequest())).toEqual({
      ok: false,
      problem: 'private-tab',
    })
    await page.openTab({ url: 'chrome://settings/' })
    expect(await service.vault.savePage(saveRequest({ url: 'chrome://settings/' }))).toEqual({
      ok: false,
      problem: 'unsupported-page',
    })
    const violetUrl = 'https://violet.example.test:8443/items/1'
    await page.openTab({ url: violetUrl })
    expect(await service.vault.savePage(saveRequest({ url: violetUrl }))).toEqual({
      ok: false,
      problem: 'violet-page',
    })
    await page.openTab()
    expect(
      await service.vault.savePage(saveRequest({ url: 'https://gallery.example.org/works/13' })),
    ).toEqual({ ok: false, problem: 'page-changed' })
    expect(page.injections).toEqual([])

    page.refuseInjection = true
    expect(await service.vault.savePage(saveRequest())).toEqual({
      ok: false,
      problem: 'page-unavailable',
    })
    expect((await service.status()).outbox.pending).toBe(0)
    expect(harness.captureRequests()).toEqual([])
  })

  it('takes a stitched full-page screenshot within the quota and restores the scroll position', async () => {
    harness.server.visualSnapshotsEnabled = true
    await harness.pair(service)
    await page.openTab()
    page.setPage(
      { width: 1000, height: 2500, viewportWidth: 1000, viewportHeight: 1000 },
      { x: 0, y: 300 },
    )

    const reply = await service.vault.savePage(saveRequest())

    expect(reply).toEqual({ ok: true, withScreenshot: true })
    expect(page.captures.map((capture) => capture.scrollY)).toEqual([0, 1000, 1500])
    const gaps = page.captures
      .slice(1)
      .map((capture, index) => capture.at - page.captures[index]!.at)
    expect(gaps.every((gap) => gap >= 500)).toBe(true)
    expect(page.draws.map((draw) => draw.y)).toEqual([0, 1000, 1500])
    expect(page.scrollPosition).toEqual({ x: 0, y: 300 })
    const [capture] = await acceptedCaptures<WebpageCaptureRequest>(1)
    expect(capture?.visualSnapshot).toBe(encodeBase64(fakeScreenshotBytes))
  })

  it('refuses a save if the browser changes servers while taking the screenshot', async () => {
    harness.server.visualSnapshotsEnabled = true
    await harness.pair(service)
    await page.openTab()
    harness.grantedOrigins.add(`${otherServerOrigin}/*`)
    page.afterCapture = async () => {
      await service.handleRequest({
        type: 'token/save',
        serverUrl: otherServerOrigin,
        deviceName: 'Laptop',
        token: fixtureManualToken,
      })
    }

    expect(await service.vault.savePage(saveRequest())).toEqual({
      ok: false,
      problem: 'not-connected',
    })
    await service.resume()
    expect((await service.status()).outbox.entryCount).toBe(0)
    expect(harness.captureRequests(harness.otherServer)).toEqual([])
  })

  it('fails rather than saving a partial screenshot', async () => {
    harness.server.visualSnapshotsEnabled = true
    await harness.pair(service)
    await page.openTab()
    page.setPage(
      { width: 1000, height: 3000, viewportWidth: 1000, viewportHeight: 1000 },
      { x: 0, y: 120 },
    )
    page.afterCapture = async (count) => {
      if (count === 2) {
        await page.updateTab({ url: 'https://gallery.example.org/works/13' })
      }
    }

    expect(await service.vault.savePage(saveRequest())).toEqual({
      ok: false,
      problem: 'page-changed',
    })
    expect(page.scrollPosition).toEqual({ x: 0, y: 120 })

    page.afterCapture = null
    await page.updateTab({ url: pageUrl })
    page.captures.length = 0
    page.setPage({ width: 1000, height: 40_000, viewportWidth: 1000, viewportHeight: 1000 })
    expect(await service.vault.savePage(saveRequest())).toEqual({
      ok: false,
      problem: 'screenshot-too-large',
    })
    expect(page.captures).toEqual([])

    page.setPage({ width: 1000, height: 1000, viewportWidth: 1000, viewportHeight: 1000 })
    vi.mocked(fakeBrowser.tabs.captureVisibleTab).mockRejectedValueOnce(new Error('Refused'))
    expect(await service.vault.savePage(saveRequest())).toEqual({
      ok: false,
      problem: 'screenshot-unavailable',
    })
    expect((await service.status()).outbox.pending).toBe(0)
    expect(harness.captureRequests()).toEqual([])
  })

  it('captures the whole document in one call where the browser can (Firefox)', async () => {
    await startBackground('document-rect')
    harness.server.visualSnapshotsEnabled = true
    await harness.pair(service)
    await page.openTab()
    page.setPage(
      { width: 1000, height: 2500, viewportWidth: 1000, viewportHeight: 1000 },
      { x: 0, y: 40 },
    )

    expect(await service.vault.savePage(saveRequest())).toEqual({ ok: true, withScreenshot: true })
    expect(page.captures).toHaveLength(1)
    expect(page.captures[0]?.options).toMatchObject({
      format: 'png',
      rect: { x: 0, y: 0, width: 1000, height: 2500 },
    })
    expect(page.scrollPosition).toEqual({ x: 0, y: 40 })
  })

  it('follows the last screenshot setting the server reported while it is unreachable', async () => {
    harness.server.visualSnapshotsEnabled = true
    await harness.pair(service)
    await page.openTab()
    expect(await service.vault.savePage(saveRequest())).toEqual({ ok: true, withScreenshot: true })
    await acceptedCaptures(1)

    harness.server.preflightMode = 'offline'
    harness.server.captureMode = 'offline'
    expect(await service.vault.savePage(saveRequest())).toEqual({ ok: true, withScreenshot: true })
    expect((await service.status()).outbox.pending).toBe(1)

    // A new pairing uses its own token verification answer, even before the first online save.
    harness.server.preflightMode = 'online'
    const verified = await service.handleRequest({
      type: 'token/save',
      serverUrl: serverOrigin,
      deviceName: 'Laptop',
      token: fixtureManualToken,
    })
    expect(verified.problem).toBeNull()
    harness.server.preflightMode = 'offline'
    expect(await service.vault.savePage(saveRequest())).toEqual({ ok: true, withScreenshot: true })
  })
})

describe('Save Image to Vault from the context menu', () => {
  function clickImage(tab: Browser.tabs.Tab, srcUrl: string): Browser.contextMenus.OnClickData {
    return {
      menuItemId: saveImageMenuId,
      mediaType: 'image',
      srcUrl,
      pageUrl: tab.url,
      frameId: 0,
      editable: false,
    }
  }

  it('saves the right-clicked image with its page address and title', async () => {
    harness.webResources.set(
      imageUrl,
      () => new Response(pngBytes, { headers: { 'Content-Type': 'image/png' } }),
    )
    await harness.pair(service)
    const tab = await page.openTab({ title: 'Harbour at dawn' })

    const reply = await service.vault.saveImage(clickImage(tab, imageUrl), tab)
    await showImageSaveResult(tab.id, reply)

    expect(reply).toEqual({ ok: true, withScreenshot: false })
    const [capture] = await acceptedCaptures<ImageCaptureRequest>(1)
    expect(capture).toMatchObject({
      tier: 'Vault',
      sha256: await sha256Hex(pngBytes),
      bytes: encodeBase64(pngBytes),
      url: imageUrl,
      sourcePageUrl: savedPageUrl,
      title: 'Harbour at dawn',
    })
    expect(harness.webRequests.map((request) => request.url)).toEqual([imageUrl])
    expect(await fakeBrowser.action.getBadgeText({ tabId: tab.id })).toBe('✓')
  })

  it('reports images it cannot read and never fetches an image the page does not show', async () => {
    harness.webResources.set(
      'https://gallery.example.org/media/notes.png',
      () => new Response('<html>not an image</html>', { headers: { 'Content-Type': 'image/png' } }),
    )
    document.body.insertAdjacentHTML('beforeend', '<img src="/media/notes.png" alt="Fake">')
    await harness.pair(service)
    const tab = await page.openTab()

    const hotlinked = await service.vault.saveImage(
      clickImage(tab, 'https://cdn.hotlink.example/photo.jpg'),
      tab,
    )
    expect(hotlinked).toEqual({ ok: false, problem: 'image-unreadable' })
    const crossRead = harness.webRequests.find((request) => request.url.includes('cdn.hotlink'))
    expect(crossRead?.init).toMatchObject({ mode: 'cors', credentials: 'omit' })

    const elsewhere = 'https://gallery.example.org/private/other.png'
    expect(await service.vault.saveImage(clickImage(tab, elsewhere), tab)).toEqual({
      ok: false,
      problem: 'image-unreadable',
    })
    expect(harness.webRequests.some((request) => request.url === elsewhere)).toBe(false)

    const notImage = await service.vault.saveImage(
      clickImage(tab, 'https://gallery.example.org/media/notes.png'),
      tab,
    )
    expect(notImage).toEqual({ ok: false, problem: 'image-unsupported' })

    await showImageSaveResult(tab.id, hotlinked)
    expect(await fakeBrowser.action.getBadgeText({ tabId: tab.id })).toBe('!')
    expect((await service.status()).outbox.pending).toBe(0)
  })

  it('refuses images in private windows and clicks that do not match the tab', async () => {
    await harness.pair(service)
    const privateTab = await page.openTab({ incognito: true })
    expect(await service.vault.saveImage(clickImage(privateTab, imageUrl), privateTab)).toEqual({
      ok: false,
      problem: 'private-tab',
    })

    const tab = await page.openTab()
    const stale = { ...clickImage(tab, imageUrl), pageUrl: 'https://gallery.example.org/works/11' }
    expect(await service.vault.saveImage(stale, tab)).toEqual({
      ok: false,
      problem: 'page-changed',
    })
    const otherMenu = { ...clickImage(tab, imageUrl), menuItemId: 'something-else' }
    expect(await service.vault.saveImage(otherMenu, tab)).toEqual({
      ok: false,
      problem: 'image-unreadable',
    })
    expect(page.injections).toEqual([])
  })
})
