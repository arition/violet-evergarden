// @vitest-environment-options {"url": "https://news.example.com/articles/1?topic=cats&access_token=abc#comments"}
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { browser } from 'wxt/browser'
import type { Browser } from 'wxt/browser'
import { fakeBrowser } from 'wxt/testing/fake-browser'
import { computeSha256 } from '@/background/imageBytes'
import type { BackgroundService } from '@/background/backgroundService'
import { encodeBase64 } from '@/lib/base64'
import type { ImageCaptureRequest, WebpageCaptureRequest } from '@/lib/captureContract'
import { defaultPassiveCaptureThresholds } from '@/lib/passiveCapturePolicy'
import type { PassiveCaptureThresholds } from '@/lib/passiveCapturePolicy'
import type { PassiveContentRequest } from '@/lib/passiveObservation'
import { BackgroundHarness, otherServerOrigin } from '@/test/backgroundHarness'
import { fixtureManualToken } from '@/test/fakeVioletServer'
import { PassivePageHarness, settleBackground } from '@/test/passivePageHarness'

const articleUrl = 'https://news.example.com/articles/1?topic=cats&access_token=abc#comments'
const paragraph =
  'Synthetic fixture paragraph about cats and the long afternoons they spend in the sun. '.repeat(8)

/** Synthetic PNG bytes: the PNG signature followed by filler. */
const pngBytes = new Uint8Array([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, 1, 2, 3, 4])

let harness: BackgroundHarness
let service: BackgroundService
let page: PassivePageHarness

beforeEach(async () => {
  fakeBrowser.reset()
  vi.useFakeTimers({
    toFake: ['setTimeout', 'clearTimeout', 'setInterval', 'clearInterval', 'Date'],
  })
  history.replaceState(null, '', articleUrl)
  document.head.innerHTML = '<link rel="canonical" href="/articles/1?topic=cats&amp;session_id=s1">'
  document.title = 'Cats in the sun'
  document.body.innerHTML = `
    <article>
      <h1>Cats in the sun</h1>
      <p>${paragraph}</p>
      <p>${paragraph} <a href="/more?token=secret-link-token&amp;page=2">More</a></p>
      <form>
        <label>Comment <input name="comment" value="hunter2-typed-value"></label>
        <textarea>draft typed by the owner</textarea>
        <div contenteditable="true">editable private draft</div>
      </form>
    </article>`
  harness = new BackgroundHarness()
  service = (await harness.start()).service
  await harness.pair(service)
  harness.grantWebsiteAccess()
  page = new PassivePageHarness(service)
  await page.openTab()
})

afterEach(() => {
  page.unloadObserver()
  vi.useRealTimers()
  vi.unstubAllGlobals()
  vi.restoreAllMocks()
})

/** Advances fake time, then lets the background and uploads finish. */
async function elapse(ms: number) {
  await vi.advanceTimersByTimeAsync(ms)
  await settleBackground()
}

/** Webpage captures the fake server accepted. */
function pageCaptures() {
  return harness.server.acceptedCaptures.filter(
    (capture): capture is WebpageCaptureRequest => 'readableMarkdown' in (capture as object),
  )
}

/** Image captures the fake server accepted. */
function imageCaptures() {
  return harness.server.acceptedCaptures.filter(
    (capture): capture is ImageCaptureRequest => 'sha256' in (capture as object),
  )
}

/**
 * Waits for at least `count` image captures, or gives up after a bounded number of rounds, and
 * returns the captures. The background hashes image bytes with Web Crypto, which finishes on a
 * worker thread, so a fixed number of `setImmediate` rounds is sometimes not enough.
 */
async function settledImageCaptures(count: number) {
  for (let round = 0; round < 20 && imageCaptures().length < count; round += 1) {
    await settleBackground()
  }
  return imageCaptures()
}

/** URLs of the accepted image captures after waiting for at least `count` of them to settle. */
async function settledImageUrls(count = 1) {
  return (await settledImageCaptures(count)).map((capture) => capture.url)
}

/** Types of the requests the observer sent to the background. */
function observerRequestTypes(spy: { mock: { calls: Array<[PassiveContentRequest, unknown]> } }) {
  return spy.mock.calls.map(([request]) => request.type)
}

/** Injects the observer into the open tab and lets it start its session. */
async function startObserving() {
  await page.observeTab()
  await settleBackground()
}

/** Saves thresholds in Settings, starting from the defaults, and lets the background settle. */
async function saveThresholds(change: Partial<PassiveCaptureThresholds>) {
  const thresholds = { ...defaultPassiveCaptureThresholds, ...change }
  const reply = await service.handleRequest({ type: 'passive/set-thresholds', thresholds })
  expect(reply.problem).toBeNull()
  await settleBackground()
}

/** Serves a synthetic image at a URL. */
function serveImage(url: string, bytes: Uint8Array = pngBytes) {
  harness.webResources.set(
    url,
    () => new Response(bytes as BufferSource, { headers: { 'Content-Type': 'image/png' } }),
  )
}

/** Adds a served image on `news.example.com` to the page and returns it. */
function addServedImage(
  path: string,
  options: {
    bytes?: Uint8Array
    natural?: [number, number]
    rendered?: [number, number]
  } = {},
) {
  serveImage(`https://news.example.com${path}`, options.bytes)
  return page.addImage(path, options.natural ?? [1000, 1000], options.rendered)
}

describe('passive page dwell', () => {
  it('captures the readable page to Stream after 10 seconds of active reading', async () => {
    await startObserving()
    expect(page.injections).toBe(1)

    await elapse(9_900)
    expect(pageCaptures()).toEqual([])

    await elapse(100)
    const [capture] = pageCaptures()
    expect(pageCaptures()).toHaveLength(1)
    expect(capture).toMatchObject({
      tier: 'Stream',
      url: 'https://news.example.com/articles/1?topic=cats',
      canonicalUrl: 'https://news.example.com/articles/1?topic=cats',
      title: 'Cats in the sun',
    })
    expect(capture?.readableMarkdown).toContain('long afternoons they spend in the sun')
    expect(capture?.readableMarkdown).toContain('https://news.example.com/more?page=2')
    expect(JSON.stringify(harness.server.acceptedCaptures)).not.toMatch(
      /hunter2|typed by the owner|editable private draft|secret-link-token|access_token|session_id/,
    )
    expect(harness.server.requests.at(-1)?.authorization).toMatch(/^Bearer ve_pat_/)
  })

  it('counts only active time and pauses while the page is hidden or unfocused', async () => {
    await startObserving()

    await elapse(5_000)
    page.setVisibility('hidden')
    await elapse(20_000)
    page.setVisibility('visible')
    await settleBackground()
    await elapse(3_000)
    page.setFocused(false)
    await elapse(20_000)
    expect(pageCaptures()).toEqual([])

    page.setFocused(true)
    await settleBackground()
    await elapse(1_900)
    expect(pageCaptures()).toEqual([])
    await elapse(100)
    expect(pageCaptures()).toHaveLength(1)
  })

  it('discards the pending dwell when the page goes away before the threshold', async () => {
    await startObserving()

    await elapse(9_000)
    page.unloadObserver()
    await elapse(30_000)

    expect(pageCaptures()).toEqual([])
    expect(harness.captureRequests()).toEqual([])
  })

  it('captures each page once and keeps going after the dwell', async () => {
    await startObserving()

    await elapse(60_000)

    expect(pageCaptures()).toHaveLength(1)
  })
})

describe('single-page app routes', () => {
  it('restarts the dwell on a History API route change and captures only the new route', async () => {
    await startObserving()

    await elapse(6_000)
    await page.navigate('/articles/2')
    // `pushState` fires no event; the observer notices the new URL within a second.
    await elapse(1_000)
    await elapse(9_900)
    expect(pageCaptures()).toEqual([])

    await elapse(100)
    expect(pageCaptures().map((capture) => capture.url)).toEqual([
      'https://news.example.com/articles/2',
    ])
  })

  it('notices hash routes', async () => {
    await startObserving()

    await elapse(6_000)
    // The browser records the new URL as the route commits, before the page's event runs.
    await page.updateTab({ url: `${location.href.split('#')[0]}#/chapter-2` })
    location.hash = '#/chapter-2'
    window.dispatchEvent(new HashChangeEvent('hashchange'))
    await settleBackground()
    await elapse(9_000)
    expect(pageCaptures()).toEqual([])

    await elapse(1_000)
    expect(pageCaptures()).toHaveLength(1)
  })

  it('stops on a sensitive route and starts again on an ordinary one', async () => {
    await startObserving()

    await elapse(3_000)
    await page.navigate('/login')
    await elapse(1_000)
    await elapse(30_000)
    expect(pageCaptures()).toEqual([])

    await page.navigate('/articles/3')
    await elapse(1_000)
    await elapse(10_000)
    expect(pageCaptures().map((capture) => capture.url)).toEqual([
      'https://news.example.com/articles/3',
    ])
  })
})

describe('privacy gate before observation', () => {
  it.each([
    ['a private window', { incognito: true }],
    ['a bank', { url: 'https://online.examplebank.com/accounts' }],
    ['webmail', { url: 'https://mail.example.com/inbox' }],
    ['the local network', { url: 'http://192.168.1.20/' }],
    ['the paired server', { url: 'https://violet.example.test/stream' }],
    ['a page without a web URL', { url: 'chrome://settings/' }],
    ['a tab that is still loading', { status: 'loading' }],
  ] as Array<[string, Partial<Browser.tabs.Tab>]>)(
    'never injects into %s',
    async (_name, change) => {
      await page.updateTab(change)

      await startObserving()

      expect(page.injections).toBe(0)
    },
  )

  it('never injects while the window is unfocused or the tab inactive', async () => {
    page.setFocused(false)
    await startObserving()
    expect(page.injections).toBe(0)

    page.setFocused(true)
    await page.updateTab({ active: false })
    vi.spyOn(fakeBrowser.tabs, 'get').mockResolvedValue({
      id: page.tabId,
      url: articleUrl,
      incognito: false,
      active: false,
      status: 'complete',
      windowId: page.windowId,
    } as never)
    await startObserving()
    expect(page.injections).toBe(0)
  })

  it('needs the browser grant for websites, separately from the pause switch', async () => {
    harness.grantedOrigins.delete('http://*/*')
    harness.grantedOrigins.delete('https://*/*')

    await startObserving()
    expect(page.injections).toBe(0)
    expect((await service.status()).websiteAccess).toBe(false)

    harness.grantWebsiteAccess()
    await startObserving()
    expect(page.injections).toBe(1)
  })

  it('never injects while paused, blocked or not paired', async () => {
    await service.handleRequest({ type: 'passive/set-paused', paused: true })
    await startObserving()
    expect(page.injections).toBe(0)

    await service.handleRequest({ type: 'passive/set-rule', domain: 'example.com', mode: 'block' })
    await service.handleRequest({ type: 'passive/set-paused', paused: false })
    await startObserving()
    expect(page.injections).toBe(0)

    await service.handleRequest({ type: 'disconnect' })
    await service.handleRequest({ type: 'passive/remove-rule', domain: 'example.com' })
    harness.grantWebsiteAccess()
    await startObserving()
    expect(page.injections).toBe(0)
  })

  it('stops a running observer as soon as the owner pauses, and starts again on resume', async () => {
    await startObserving()
    await elapse(5_000)

    const requests = vi.spyOn(service.passiveTabs, 'handleRequest')
    await service.handleRequest({ type: 'passive/set-paused', paused: true })
    await elapse(30_000)
    expect(pageCaptures()).toEqual([])
    // The observer stopped at once, so it never extracted or sent the page.
    expect(observerRequestTypes(requests)).not.toContain('passive/page')

    await service.handleRequest({ type: 'passive/set-paused', paused: false })
    await settleBackground()
    expect(page.injections).toBe(1)
    await elapse(9_900)
    expect(pageCaptures()).toEqual([])
    await elapse(100)
    expect(pageCaptures()).toHaveLength(1)
  })

  it('stops a running observer when its domain is blocked', async () => {
    await startObserving()
    await elapse(5_000)

    const requests = vi.spyOn(service.passiveTabs, 'handleRequest')
    await service.handleRequest({
      type: 'passive/set-rule',
      domain: 'example.com',
      mode: 'block',
    })
    await elapse(30_000)

    expect(pageCaptures()).toEqual([])
    expect(observerRequestTypes(requests)).not.toContain('passive/page')
  })

  it('stops a running observer when website access is taken back', async () => {
    await startObserving()
    await elapse(5_000)

    harness.grantedOrigins.delete('http://*/*')
    harness.grantedOrigins.delete('https://*/*')
    await service.passiveTabs.refreshAll()
    await elapse(30_000)

    expect(pageCaptures()).toEqual([])
  })

  it('does not queue a capture when the tab is no longer active at that moment', async () => {
    await startObserving()
    await elapse(5_000)
    vi.spyOn(fakeBrowser.tabs, 'get').mockResolvedValue({
      id: page.tabId,
      url: articleUrl,
      incognito: false,
      active: false,
      status: 'complete',
      windowId: page.windowId,
    } as never)

    await elapse(10_000)

    expect(pageCaptures()).toEqual([])
  })
})

describe('observer message binding', () => {
  /** The sender the browser would attach for the observer's document. */
  function observerSender(change: Partial<Browser.runtime.MessageSender> = {}) {
    return {
      id: browser.runtime.id,
      tab: { id: page.tabId } as Browser.tabs.Tab,
      frameId: 0,
      documentId: 'document-1',
      url: location.href,
      ...change,
    }
  }

  const hello: PassiveContentRequest = { type: 'passive/hello', url: articleUrl }

  it('refuses requests from other frames, extensions, URLs, documents and pairings', async () => {
    const tabs = service.passiveTabs
    expect(await tabs.handleRequest(hello, observerSender({ frameId: 3 }))).toEqual({
      capture: 'none',
      queued: false,
    })
    expect(
      await tabs.handleRequest(hello, observerSender({ id: 'other-extension' })),
    ).toMatchObject({ capture: 'none' })
    expect(await tabs.handleRequest(hello, observerSender({ tab: undefined }))).toMatchObject({
      capture: 'none',
    })
    expect(
      await tabs.handleRequest(hello, observerSender({ url: 'https://other.example.net/' })),
    ).toMatchObject({ capture: 'none' })
    expect(
      await tabs.handleRequest(
        { type: 'passive/hello', url: 'https://news.example.com/not-the-tab-url' },
        observerSender(),
      ),
    ).toMatchObject({ capture: 'none' })

    const granted = await tabs.handleRequest(hello, observerSender())
    expect(granted).toMatchObject({ capture: 'pages-and-images' })
    const sessionId = 'sessionId' in granted ? granted.sessionId : ''
    const capture: PassiveContentRequest = {
      type: 'passive/page',
      sessionId,
      url: articleUrl,
      canonicalUrl: null,
      title: 'Forged',
      readableMarkdown: 'Forged text',
    }

    expect(
      await tabs.handleRequest(capture, observerSender({ documentId: 'document-2' })),
    ).toMatchObject({ capture: 'none', queued: false })
    expect(
      await tabs.handleRequest({ ...capture, sessionId: 'session-unknown' }, observerSender()),
    ).toMatchObject({ capture: 'none', queued: false })

    const paired = await service.handleRequest({
      type: 'token/save',
      serverUrl: otherServerOrigin,
      deviceName: 'Laptop',
      token: fixtureManualToken,
    })
    expect(paired.status.connection?.serverOrigin).toBe(otherServerOrigin)
    expect((await tabs.handleRequest(capture, observerSender())).queued).toBe(false)
    await settleBackground()
    expect(harness.captureRequests()).toEqual([])
    expect(harness.captureRequests(harness.otherServer)).toEqual([])
  })

  it('refuses captures from an observer the background replaced', async () => {
    const tabs = service.passiveTabs
    const first = await tabs.handleRequest(hello, observerSender())
    await tabs.handleRequest(hello, observerSender())
    const sessionId = 'sessionId' in first ? first.sessionId : ''

    const reply = await tabs.handleRequest(
      {
        type: 'passive/page',
        sessionId,
        url: articleUrl,
        canonicalUrl: null,
        title: 'Stale',
        readableMarkdown: 'Stale text',
      },
      observerSender(),
    )

    expect(reply).toEqual({ capture: 'none', queued: false })
  })
})

describe('viewport image sweeping', () => {
  it('captures a large image in view for 1.5 seconds with its bytes and page link', async () => {
    serveImage('https://news.example.com/media/cat.png?sig=abc')
    const image = page.addImage('/media/cat.png?sig=abc', [1200, 800], [600, 400])
    await startObserving()

    page.showImage(image, 1)
    await elapse(1_400)
    expect(imageCaptures()).toEqual([])
    await elapse(100)

    expect(await settledImageCaptures(1)).toEqual([
      {
        captureId: expect.any(String),
        capturedAt: new Date(harness.now).toISOString(),
        tier: 'Stream',
        sha256: await computeSha256(pngBytes),
        bytes: encodeBase64(pngBytes),
        url: 'https://news.example.com/media/cat.png',
        sourcePageUrl: 'https://news.example.com/articles/1?topic=cats',
        title: 'Cats in the sun',
      },
    ])
    expect(harness.webRequests).toEqual([
      {
        url: 'https://news.example.com/media/cat.png?sig=abc',
        init: expect.objectContaining({
          mode: 'same-origin',
          credentials: 'same-origin',
          cache: 'force-cache',
        }),
      },
    ])
  })

  it('reads a cross-origin image only through CORS without credentials, and skips it otherwise', async () => {
    serveImage('https://cdn.example.net/open.png')
    const open = page.addImage('https://cdn.example.net/open.png', [800, 800])
    const closed = page.addImage('https://hotlink.example.org/closed.png', [800, 800])
    await startObserving()

    page.showImage(open, 1)
    page.showImage(closed, 1)
    await elapse(1_500)
    await elapse(0)

    expect(await settledImageUrls()).toEqual(['https://cdn.example.net/open.png'])
    for (const request of harness.webRequests) {
      expect(request.init).toMatchObject({ mode: 'cors', credentials: 'omit' })
      expect(request.init).not.toHaveProperty('referrer')
    }
  })

  it('skips images that leave the view early, are too small or are seen while the page is hidden', async () => {
    serveImage('https://news.example.com/brief.png')
    serveImage('https://news.example.com/small.png')
    serveImage('https://news.example.com/thumb.png')
    serveImage('https://news.example.com/hidden.png')
    serveImage('https://news.example.com/sliver.png')
    const brief = page.addImage('/brief.png', [1000, 1000])
    const small = page.addImage('/small.png', [299, 1000])
    const thumb = page.addImage('/thumb.png', [1000, 1000], [200, 200])
    const hidden = page.addImage('/hidden.png', [1000, 1000])
    const sliver = page.addImage('/sliver.png', [1000, 1000])
    await startObserving()

    page.showImage(brief, 1)
    page.showImage(small, 1)
    page.showImage(thumb, 1)
    page.showImage(sliver, 0.4)
    await elapse(1_400)
    page.showImage(brief, 0)
    page.setVisibility('hidden')
    page.showImage(hidden, 1)
    await elapse(5_000)

    expect(imageCaptures()).toEqual([])
    expect(harness.webRequests).toEqual([])
  })

  it('refuses bytes that are not an image, such as a sign-in page or malformed WebP', async () => {
    harness.webResources.set(
      'https://news.example.com/media/protected.png',
      () =>
        new Response('<html>Please sign in</html>', { headers: { 'Content-Type': 'text/html' } }),
    )
    harness.webResources.set(
      'https://news.example.com/media/bad.webp',
      () =>
        new Response(new Uint8Array([0x52, 0x49, 0x46, 0x46, 0, 0, 0, 0, 0x57, 0x45, 0x42, 0x50]), {
          headers: { 'Content-Type': 'image/webp' },
        }),
    )
    const image = page.addImage('/media/protected.png', [800, 800])
    const badWebp = page.addImage('/media/bad.webp', [800, 800])
    await startObserving()

    page.showImage(image, 1)
    page.showImage(badWebp, 1)
    await elapse(1_500)
    await elapse(0)

    expect(harness.webRequests).toHaveLength(2)
    expect(imageCaptures()).toEqual([])
  })

  it('captures pages but no images on a Pages Only domain', async () => {
    await service.handleRequest({
      type: 'passive/set-rule',
      domain: 'news.example.com',
      mode: 'pages-only',
    })
    serveImage('https://news.example.com/media/cat.png')
    const image = page.addImage('/media/cat.png', [1200, 800])
    await startObserving()

    page.showImage(image, 1)
    await elapse(10_000)

    expect(harness.webRequests).toEqual([])
    expect(imageCaptures()).toEqual([])
    expect(pageCaptures()).toHaveLength(1)
  })
})

describe('configurable passive capture thresholds', () => {
  it('captures the page after a custom dwell time', async () => {
    await saveThresholds({ pageDwellMs: 4_000 })
    await startObserving()

    await elapse(3_900)
    expect(pageCaptures()).toEqual([])
    await elapse(100)

    expect(pageCaptures()).toHaveLength(1)
  })

  it('captures an image after a custom visibility wait', async () => {
    await saveThresholds({ imageVisibleMs: 600 })
    const image = addServedImage('/media/quick.png')
    await startObserving()

    page.showImage(image, 1)
    await elapse(500)
    expect(imageCaptures()).toEqual([])
    await elapse(100)

    expect(await settledImageUrls()).toEqual(['https://news.example.com/media/quick.png'])
  })

  it('captures only images that reach a custom visible area', async () => {
    await saveThresholds({ imageVisiblePercent: 80 })
    const partly = addServedImage('/media/partly.png')
    const mostly = addServedImage('/media/mostly.png')
    await startObserving()

    page.showImage(partly, 0.7)
    page.showImage(mostly, 0.8)
    await elapse(1_500)

    expect(await settledImageUrls()).toEqual(['https://news.example.com/media/mostly.png'])
  })

  it('captures images down to a custom minimum size', async () => {
    await saveThresholds({ minImageSidePx: 200 })
    const medium = addServedImage('/media/medium.png', { natural: [200, 200] })
    const narrow = addServedImage('/media/narrow.png', {
      natural: [400, 400],
      rendered: [199, 400],
    })
    await startObserving()

    page.showImage(medium, 1)
    page.showImage(narrow, 1)
    await elapse(1_500)

    expect(await settledImageUrls()).toEqual(['https://news.example.com/media/medium.png'])
  })

  it('stops capturing images on a route after a custom maximum', async () => {
    await saveThresholds({ maxImagesPerRoute: 2 })
    // Distinct bytes per image, since the background skips bytes it already queued.
    const images = ['/media/a.png', '/media/b.png', '/media/c.png'].map((path, index) =>
      addServedImage(path, { bytes: new Uint8Array([...pngBytes, index]) }),
    )
    await startObserving()

    for (const image of images) {
      page.showImage(image, 1)
    }
    await elapse(6_500)

    expect(await settledImageCaptures(3)).toHaveLength(2)
  })

  it('keeps a running route on its thresholds after returning to it or a ping', async () => {
    const image = addServedImage('/media/cat.png')
    await startObserving()
    await elapse(5_000)

    await saveThresholds({ pageDwellMs: 3_000, imageVisiblePercent: 80 })
    page.setFocused(false)
    page.setFocused(true)
    await settleBackground()
    // A background restart pings the observer, which starts a new session on the same route.
    await browser.tabs.sendMessage(page.tabId, { type: 'passive/ping' })
    await settleBackground()

    page.showImage(image, 0.6)
    await elapse(4_900)
    expect(pageCaptures()).toEqual([])
    await elapse(100)

    expect(pageCaptures()).toHaveLength(1)
    expect(await settledImageUrls()).toEqual(['https://news.example.com/media/cat.png'])
  })

  it('applies newly saved thresholds on the next single-page app route', async () => {
    await startObserving()
    await elapse(5_000)

    await saveThresholds({ pageDwellMs: 3_000, imageVisiblePercent: 80 })
    const partly = addServedImage('/media/partly.png')
    const mostly = addServedImage('/media/mostly.png')
    await page.navigate('/articles/2')
    await elapse(1_000)

    page.showImage(partly, 0.6)
    page.showImage(mostly, 0.8)
    await elapse(2_900)
    expect(pageCaptures()).toEqual([])
    await elapse(100)

    expect(pageCaptures().map((capture) => capture.url)).toEqual([
      'https://news.example.com/articles/2',
    ])
    expect(await settledImageUrls()).toEqual(['https://news.example.com/media/mostly.png'])
  })

  it('applies newly saved thresholds on the next page load', async () => {
    await startObserving()
    await elapse(5_000)

    await saveThresholds({ pageDwellMs: 3_000 })
    page.unloadObserver()
    await startObserving()
    expect(page.injections).toBe(2)

    await elapse(2_900)
    expect(pageCaptures()).toEqual([])
    await elapse(100)
    expect(pageCaptures()).toHaveLength(1)
  })

  it('uses thresholds from the new route check when a previous capture reply arrives late', async () => {
    await saveThresholds({ pageDwellMs: 4_000 })
    await startObserving()
    const tabs = service.passiveTabs
    const handle = tabs.handleRequest.bind(tabs)
    const pageReply = Promise.withResolvers<void>()
    const checkReply = Promise.withResolvers<void>()
    vi.spyOn(tabs, 'handleRequest').mockImplementation(async (request, sender) => {
      if (request.type === 'passive/page') {
        const reply = await handle(request, sender)
        await pageReply.promise
        return reply
      }
      if (request.type === 'passive/check') {
        await checkReply.promise
      }
      return handle(request, sender)
    })

    // The first route's capture is still waiting for its reply when the route changes.
    await elapse(4_000)
    await page.navigate('/articles/2')
    await elapse(1_000)
    await saveThresholds({ pageDwellMs: 8_000 })
    pageReply.resolve()
    await settleBackground()
    checkReply.resolve()
    await settleBackground()

    await elapse(7_900)
    expect(pageCaptures().map((capture) => capture.url)).toEqual([
      'https://news.example.com/articles/1?topic=cats',
    ])
    await elapse(100)
    expect(pageCaptures().map((capture) => capture.url)).toEqual([
      'https://news.example.com/articles/1?topic=cats',
      'https://news.example.com/articles/2',
    ])
  })

  it.each([
    ['pausing', { type: 'passive/set-paused', paused: true }],
    ['blocking the domain', { type: 'passive/set-rule', domain: 'example.com', mode: 'block' }],
  ] as const)('stops a route on custom thresholds right away when %s', async (_name, request) => {
    await saveThresholds({ pageDwellMs: 4_000, imageVisibleMs: 2_000 })
    const image = addServedImage('/media/cat.png')
    await startObserving()
    page.showImage(image, 1)
    await elapse(1_000)

    await service.handleRequest(request)
    await elapse(30_000)

    expect(pageCaptures()).toEqual([])
    expect(imageCaptures()).toEqual([])
    expect(harness.webRequests).toEqual([])
  })
})
