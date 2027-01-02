import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { browser } from 'wxt/browser'
import type { Browser } from 'wxt/browser'
import { fakeBrowser } from 'wxt/testing/fake-browser'
import type { BackgroundService } from '@/background/backgroundService'
import { encodeBase64 } from '@/lib/base64'
import { isBackgroundRequest } from '@/lib/backgroundMessages'
import type { PassiveContentRequest } from '@/lib/passiveObservation'
import { defaultPassiveCaptureThresholds, maxDomainRules } from '@/lib/passiveCapturePolicy'
import type { PassiveCaptureThresholds } from '@/lib/passiveCapturePolicy'
import { BackgroundHarness, serverOrigin } from '@/test/backgroundHarness'

let harness: BackgroundHarness

beforeEach(() => {
  fakeBrowser.reset()
  harness = new BackgroundHarness()
})

afterEach(() => {
  vi.restoreAllMocks()
})

/** A normal-window tab, as the browser's `tabs` API describes it. */
function normalTab(url: string) {
  return { url, incognito: false }
}

/** Starts the background and pairs it with the main fake server. */
async function pairedService() {
  const { service } = await harness.start()
  await harness.pair(service)
  return service
}

describe('passive capture decisions in the background', () => {
  it('stays off before pairing and turns on for ordinary pages once paired', async () => {
    const { service } = await harness.start()

    expect(await service.passiveCaptureFor(normalTab('https://news.example.com/'))).toEqual({
      capture: 'none',
      reason: 'not-paired',
    })

    await harness.pair(service)

    expect(await service.passiveCaptureFor(normalTab('https://news.example.com/'))).toEqual({
      capture: 'pages-and-images',
      rule: null,
    })
  })

  it('reads private state only from the browser tab record', async () => {
    const service = await pairedService()
    const url = 'https://news.example.com/'

    expect(await service.passiveCaptureFor({ url, incognito: true })).toEqual({
      capture: 'none',
      reason: 'private-tab',
    })
    expect(
      await service.passiveCaptureFor({ url, incognito: undefined as unknown as boolean }),
    ).toEqual({ capture: 'none', reason: 'private-tab' })
    expect(await service.passiveCaptureFor({ incognito: false })).toEqual({
      capture: 'none',
      reason: 'unsupported-url',
    })
  })

  it('skips the paired server itself', async () => {
    const service = await pairedService()

    expect(await service.passiveCaptureFor(normalTab(`${serverOrigin}/stream`))).toEqual({
      capture: 'none',
      reason: 'violet-server',
    })
  })

  it('turns capture off when settings cannot be read', async () => {
    const service = await pairedService()
    vi.spyOn(fakeBrowser.storage.local, 'get').mockRejectedValue(new Error('storage broke'))

    expect(await service.passiveCaptureFor(normalTab('https://news.example.com/'))).toEqual({
      capture: 'none',
      reason: 'settings-unavailable',
    })
  })

  it('stores no page the owner visits while deciding', async () => {
    const service = await pairedService()
    const before = JSON.stringify(await fakeBrowser.storage.local.get(null))

    await service.passiveCaptureFor(normalTab('https://diary.example.com/private-entry'))
    await service.passiveCaptureFor(normalTab('https://www.chase.com/'))

    const after = JSON.stringify(await fakeBrowser.storage.local.get(null))
    expect(after).toBe(before)
    expect(after).not.toContain('diary.example.com')
    expect(harness.server.requests.map((request) => request.path)).not.toContain(
      '/api/ingest/preflight',
    )
  })
})

describe('passive capture settings requests', () => {
  it('keeps the global pause across a background restart', async () => {
    const service = await pairedService()

    const reply = await service.handleRequest({ type: 'passive/set-paused', paused: true })
    expect(reply.problem).toBeNull()
    expect(reply.status.passiveCapture.paused).toBe(true)

    const restarted = (await harness.start()).service
    expect(await restarted.passiveCaptureFor(normalTab('https://news.example.com/'))).toEqual({
      capture: 'none',
      reason: 'paused',
    })

    await restarted.handleRequest({ type: 'passive/set-paused', paused: false })
    expect(await restarted.passiveCaptureFor(normalTab('https://news.example.com/'))).toEqual({
      capture: 'pages-and-images',
      rule: null,
    })
  })

  it('adds, changes and removes domain rules in canonical form', async () => {
    const service = await pairedService()

    const added = await service.handleRequest({
      type: 'passive/set-rule',
      domain: ' https://Gallery.Example/art ',
      mode: 'pages-only',
    })
    expect(added.problem).toBeNull()
    expect(added.status.passiveCapture.rules).toEqual([
      { domain: 'gallery.example', mode: 'pages-only' },
    ])
    expect(await service.passiveCaptureFor(normalTab('https://img.gallery.example/1'))).toEqual({
      capture: 'pages',
      rule: { domain: 'gallery.example', mode: 'pages-only' },
    })

    const changed = await service.handleRequest({
      type: 'passive/set-rule',
      domain: 'gallery.example',
      mode: 'block',
    })
    expect(changed.status.passiveCapture.rules).toEqual([
      { domain: 'gallery.example', mode: 'block' },
    ])
    expect(await service.passiveCaptureFor(normalTab('https://img.gallery.example/1'))).toEqual({
      capture: 'none',
      reason: 'blocked-domain',
    })

    const removed = await service.handleRequest({
      type: 'passive/remove-rule',
      domain: 'gallery.example',
    })
    expect(removed.status.passiveCapture.rules).toEqual([])
  })

  it('refuses a domain it cannot read without changing the rules', async () => {
    const { service } = await harness.start()

    const reply = await service.handleRequest({
      type: 'passive/set-rule',
      domain: 'com',
      mode: 'block',
    })

    expect(reply.problem).toBe('invalid-domain')
    expect(reply.status.passiveCapture.rules).toEqual([])
  })

  it('refuses a new rule once the list is full but still changes existing ones', async () => {
    const { service } = await harness.start()
    await fakeBrowser.storage.local.set({
      'violet:passiveCapture': {
        paused: false,
        rules: Array.from({ length: maxDomainRules }, (_, index) => ({
          domain: `site${index}.example`,
          mode: 'block',
        })),
      },
    })

    const added = await service.handleRequest({
      type: 'passive/set-rule',
      domain: 'one-more.example',
      mode: 'block',
    })
    expect(added.problem).toBe('too-many-rules')
    expect(added.status.passiveCapture.rules).toHaveLength(maxDomainRules)

    const changed = await service.handleRequest({
      type: 'passive/set-rule',
      domain: 'site0.example',
      mode: 'pages-only',
    })
    expect(changed.problem).toBeNull()
  })

  it('keeps concurrent passive capture setting updates without overwriting earlier writes', async () => {
    const { service } = await harness.start()

    const [paused, firstRule, secondRule] = await Promise.all([
      service.handleRequest({ type: 'passive/set-paused', paused: true }),
      service.handleRequest({
        type: 'passive/set-rule',
        domain: 'alpha.example',
        mode: 'pages-only',
      }),
      service.handleRequest({
        type: 'passive/set-rule',
        domain: 'beta.example',
        mode: 'block',
      }),
    ])

    expect([paused.problem, firstRule.problem, secondRule.problem]).toEqual([null, null, null])
    expect((await service.status()).passiveCapture).toEqual({
      paused: true,
      rules: [
        { domain: 'alpha.example', mode: 'pages-only' },
        { domain: 'beta.example', mode: 'block' },
      ],
      thresholds: defaultPassiveCaptureThresholds,
    })
  })

  it('pauses capture when the stored settings are malformed', async () => {
    const service = await pairedService()
    await fakeBrowser.storage.local.set({
      'violet:passiveCapture': { paused: false, rules: [{ domain: 'example.com', mode: 'allow' }] },
    })

    expect((await service.status()).passiveCapture).toEqual({
      paused: true,
      rules: [],
      thresholds: defaultPassiveCaptureThresholds,
    })
    expect(await service.passiveCaptureFor(normalTab('https://news.example.com/'))).toEqual({
      capture: 'none',
      reason: 'paused',
    })
  })

  it.each([
    { type: 'tab/status', tabId: 'seven' },
    { type: 'passive/set-paused', paused: 'yes' },
    { type: 'passive/set-rule', domain: 'example.com', mode: 'allow' },
    { type: 'passive/set-rule', mode: 'block' },
    { type: 'passive/remove-rule', domain: 42 },
  ])('rejects the malformed message %j', (message) => {
    expect(isBackgroundRequest(message)).toBe(false)
  })
})

/** Valid thresholds that differ from the defaults in every field. */
const customThresholds: PassiveCaptureThresholds = {
  pageDwellMs: 25_000,
  imageVisibleMs: 2_300,
  imageVisiblePercent: 75,
  minImageSidePx: 640,
  maxImagesPerRoute: 12,
}

describe('passive capture threshold requests', () => {
  it.each<[string, PassiveCaptureThresholds]>([
    ['custom thresholds', customThresholds],
    ['the defaults', defaultPassiveCaptureThresholds],
    [
      'the lowest values',
      {
        pageDwellMs: 1_000,
        imageVisibleMs: 500,
        imageVisiblePercent: 10,
        minImageSidePx: 50,
        maxImagesPerRoute: 1,
      },
    ],
    [
      'the highest values',
      {
        pageDwellMs: 300_000,
        imageVisibleMs: 30_000,
        imageVisiblePercent: 100,
        minImageSidePx: 4_096,
        maxImagesPerRoute: 200,
      },
    ],
  ])('accepts a set-thresholds message with %s', (_name, thresholds) => {
    expect(isBackgroundRequest({ type: 'passive/set-thresholds', thresholds })).toBe(true)
  })

  it.each([
    ['no thresholds', undefined],
    ['a list', [customThresholds]],
    ['a missing field', { ...customThresholds, maxImagesPerRoute: undefined }],
    ['a dwell below the range', { ...customThresholds, pageDwellMs: 0 }],
    ['a dwell off its step', { ...customThresholds, pageDwellMs: 10_500 }],
    ['an image wait above the range', { ...customThresholds, imageVisibleMs: 30_100 }],
    ['a fractional percent', { ...customThresholds, imageVisiblePercent: 50.5 }],
    ['a text image size', { ...customThresholds, minImageSidePx: '300' }],
    ['an image limit above the range', { ...customThresholds, maxImagesPerRoute: 201 }],
  ])('rejects a set-thresholds message with %s', (_name, thresholds) => {
    expect(isBackgroundRequest({ type: 'passive/set-thresholds', thresholds })).toBe(false)
  })

  it('saves custom thresholds and keeps them across a background restart', async () => {
    const service = await pairedService()
    await service.handleRequest({ type: 'passive/set-rule', domain: 'example.com', mode: 'block' })

    const reply = await service.handleRequest({
      type: 'passive/set-thresholds',
      thresholds: customThresholds,
    })
    expect(reply.problem).toBeNull()
    expect(reply.status.passiveCapture.thresholds).toEqual(customThresholds)

    const restarted = (await harness.start()).service
    expect((await restarted.status()).passiveCapture).toEqual({
      paused: false,
      rules: [{ domain: 'example.com', mode: 'block' }],
      thresholds: customThresholds,
    })
  })

  it('restores default thresholds when saved', async () => {
    const service = await pairedService()
    await service.handleRequest({ type: 'passive/set-thresholds', thresholds: customThresholds })

    const reply = await service.handleRequest({
      type: 'passive/set-thresholds',
      thresholds: defaultPassiveCaptureThresholds,
    })

    expect(reply.problem).toBeNull()
    expect(reply.status.passiveCapture.thresholds).toEqual(defaultPassiveCaptureThresholds)
  })

  it('keeps only the five threshold fields from the message', async () => {
    const service = await pairedService()

    const reply = await service.handleRequest({
      type: 'passive/set-thresholds',
      thresholds: { ...customThresholds, trackEverything: true } as PassiveCaptureThresholds,
    })

    expect(reply.problem).toBeNull()
    expect(reply.status.passiveCapture.thresholds).toEqual(customThresholds)
    expect(JSON.stringify(await fakeBrowser.storage.local.get(null))).not.toContain(
      'trackEverything',
    )
  })

  it('refuses invalid thresholds and leaves the saved settings unchanged', async () => {
    const service = await pairedService()
    await service.handleRequest({ type: 'passive/set-thresholds', thresholds: customThresholds })
    const before = await service.status()

    const reply = await service.handleRequest({
      type: 'passive/set-thresholds',
      thresholds: { ...customThresholds, imageVisiblePercent: 5 },
    })

    expect(reply.problem).toBe('invalid-thresholds')
    expect(reply.retryAfterSeconds).toBeNull()
    expect(reply.status.passiveCapture).toEqual(before.passiveCapture)
    const restarted = (await harness.start()).service
    expect((await restarted.status()).passiveCapture.thresholds).toEqual(customThresholds)
  })
})

/** Synthetic PNG bytes: the PNG signature followed by filler. */
const pngBytes = new Uint8Array([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, 1, 2, 3, 4])

/**
 * Opens a loaded tab as the active tab of a focused window and returns helpers that send
 * observer requests from its top frame with the sender metadata the browser attaches.
 */
async function openObservedTab(service: BackgroundService, url: string, isIncognito = false) {
  const browserWindow = await fakeBrowser.windows.create({ focused: true })
  const tab = await fakeBrowser.tabs.create({ url, active: true, windowId: browserWindow?.id })
  const tabId = tab.id ?? -1
  await fakeBrowser.tabs.update(tabId, {
    status: 'complete',
    incognito: isIncognito,
  } as Browser.tabs.UpdateProperties)
  if (!vi.isMockFunction(fakeBrowser.windows.get)) {
    const getWindow = fakeBrowser.windows.get.bind(fakeBrowser.windows)
    vi.spyOn(fakeBrowser.windows, 'get').mockImplementation((async (windowId: number) => {
      const found = await getWindow(windowId)
      return found === undefined ? undefined : { ...found, focused: true }
    }) as never)
  }
  const sender = (): Browser.runtime.MessageSender => ({
    id: browser.runtime.id,
    tab: { id: tabId } as Browser.tabs.Tab,
    frameId: 0,
    documentId: 'document-1',
    url,
  })
  let sessionId = ''
  let imageCount = 0
  const send = async (request: PassiveContentRequest) => {
    const reply = await service.passiveTabs.handleRequest(request, sender())
    if ('sessionId' in reply) {
      sessionId = reply.sessionId
    }
    return reply
  }
  return {
    tabId,
    /** Requests the tab's status as the popup does. */
    readStatus: async () => (await service.handleRequest({ type: 'tab/status', tabId })).tabStatus,
    hello: (pageUrl = url) => send({ type: 'passive/hello', url: pageUrl }),
    /** Moves the tab to another route via the History API and reports the route check. */
    navigate: async (pageUrl: string) => {
      await fakeBrowser.tabs.update(tabId, { url: pageUrl })
      return send({ type: 'passive/check', sessionId, url: pageUrl })
    },
    capturePage: (pageUrl: string) =>
      send({
        type: 'passive/page',
        sessionId,
        url: pageUrl,
        canonicalUrl: null,
        title: 'Synthetic page',
        readableMarkdown: 'Synthetic readable text.',
      }),
    captureImage: (pageUrl: string) => {
      imageCount += 1
      return send({
        type: 'passive/image',
        sessionId,
        pageUrl,
        canonicalPageUrl: null,
        title: 'Synthetic page',
        imageUrl: `https://news.example.com/media/${imageCount}.png`,
        bytes: encodeBase64(new Uint8Array([...pngBytes, imageCount])),
      })
    },
  }
}

describe('passive session thresholds', () => {
  it('sends the default thresholds with every active reply before any are saved', async () => {
    const service = await pairedService()
    harness.grantWebsiteAccess()
    const url = 'https://news.example.com/articles/1'
    const tab = await openObservedTab(service, url)
    const nextRoute = 'https://news.example.com/articles/2'

    const replies = [
      await tab.hello(),
      await tab.capturePage(url),
      await tab.captureImage(url),
      await tab.navigate(nextRoute),
    ]

    for (const reply of replies) {
      expect(reply).toMatchObject({
        capture: 'pages-and-images',
        thresholds: defaultPassiveCaptureThresholds,
      })
    }
  })

  it('sends the saved thresholds on the next hello and route check', async () => {
    const service = await pairedService()
    harness.grantWebsiteAccess()
    const commands: unknown[] = []
    vi.spyOn(fakeBrowser.tabs, 'sendMessage').mockImplementation((async (
      _tabId: number,
      command: unknown,
    ) => {
      commands.push(command)
      return true
    }) as never)
    const url = 'https://news.example.com/articles/1'
    const tab = await openObservedTab(service, url)
    const started = await tab.hello()
    const sessionId = 'sessionId' in started ? started.sessionId : null
    expect(sessionId).toEqual(expect.any(String))

    await service.handleRequest({ type: 'passive/set-thresholds', thresholds: customThresholds })

    const nextRoute = 'https://news.example.com/articles/2'
    expect(await tab.navigate(nextRoute)).toEqual({
      capture: 'pages-and-images',
      sessionId,
      queued: false,
      thresholds: customThresholds,
    })
    expect(await tab.hello(nextRoute)).toMatchObject({ thresholds: customThresholds })
    // The running observer hears about the change only through the unchanged policy command.
    expect(commands).toContainEqual({
      type: 'passive/policy',
      sessionId,
      capture: 'pages-and-images',
    })
  })

  it('sends the saved thresholds when a capture is dropped because the tab lost focus', async () => {
    const service = await pairedService()
    harness.grantWebsiteAccess()
    await service.handleRequest({ type: 'passive/set-thresholds', thresholds: customThresholds })
    const url = 'https://news.example.com/articles/1'
    const tab = await openObservedTab(service, url)
    await tab.hello()
    // The owner switched to another window just before the capture arrived.
    vi.mocked(fakeBrowser.windows.get).mockResolvedValue({ focused: false } as never)

    expect(await tab.capturePage(url)).toMatchObject({
      capture: 'pages-and-images',
      queued: false,
      thresholds: customThresholds,
    })
  })

  it('keeps sending the saved thresholds after the settings are reloaded', async () => {
    const service = await pairedService()
    await service.handleRequest({ type: 'passive/set-thresholds', thresholds: customThresholds })

    const restarted = (await harness.start()).service
    harness.grantWebsiteAccess()
    const url = 'https://news.example.com/articles/1'
    const tab = await openObservedTab(restarted, url)

    expect(await tab.hello()).toMatchObject({
      capture: 'pages-and-images',
      thresholds: customThresholds,
    })
    expect(await tab.navigate('https://news.example.com/articles/2')).toMatchObject({
      thresholds: customThresholds,
    })
  })

  it('sends no thresholds when capture is refused', async () => {
    const service = await pairedService()
    harness.grantWebsiteAccess()
    await service.handleRequest({ type: 'passive/set-thresholds', thresholds: customThresholds })
    await service.handleRequest({ type: 'passive/set-paused', paused: true })
    const tab = await openObservedTab(service, 'https://news.example.com/articles/1')

    expect(await tab.hello()).toEqual({ capture: 'none', queued: false })
  })
})

describe('current tab status', () => {
  it('reports observing, then captured with the viewport image count, and resets on a new route', async () => {
    const service = await pairedService()
    harness.grantWebsiteAccess()
    const url = 'https://news.example.com/articles/1'
    const tab = await openObservedTab(service, url)

    expect(await tab.readStatus()).toEqual({
      tabId: tab.tabId,
      capture: 'pages-and-images',
      host: 'news.example.com',
      effectiveRule: null,
      exactHostRule: null,
      progress: null,
    })

    await tab.hello()
    expect(await tab.readStatus()).toMatchObject({
      progress: { phase: 'observing', imagesCaptured: 0 },
    })

    expect((await tab.capturePage(url)).queued).toBe(true)
    expect((await tab.captureImage(url)).queued).toBe(true)
    expect((await tab.captureImage(url)).queued).toBe(true)
    expect(await tab.readStatus()).toMatchObject({
      progress: { phase: 'captured', imagesCaptured: 2 },
    })

    const nextRoute = 'https://news.example.com/articles/2'
    await tab.navigate(nextRoute)
    expect(await tab.readStatus()).toMatchObject({
      progress: { phase: 'observing', imagesCaptured: 0 },
    })
    await tab.captureImage(nextRoute)
    expect(await tab.readStatus()).toMatchObject({
      progress: { phase: 'observing', imagesCaptured: 1 },
    })
  })

  it('counts only captures that reached the outbox', async () => {
    const service = await pairedService()
    harness.grantWebsiteAccess()
    await service.handleRequest({
      type: 'passive/set-rule',
      domain: 'news.example.com',
      mode: 'pages-only',
    })
    const url = 'https://news.example.com/articles/1'
    const tab = await openObservedTab(service, url)
    await tab.hello()

    expect((await tab.captureImage(url)).queued).toBe(false)

    expect(await tab.readStatus()).toMatchObject({
      capture: 'pages',
      effectiveRule: { domain: 'news.example.com', mode: 'pages-only' },
      exactHostRule: { domain: 'news.example.com', mode: 'pages-only' },
      progress: { phase: 'observing', imagesCaptured: 0 },
    })
  })

  it('reports an inherited rule separately from a rule on the exact host', async () => {
    const service = await pairedService()
    harness.grantWebsiteAccess()
    await service.handleRequest({ type: 'passive/set-rule', domain: 'example.com', mode: 'block' })
    await service.handleRequest({
      type: 'passive/set-rule',
      domain: 'news.example.com',
      mode: 'always-stream',
    })
    const tab = await openObservedTab(service, 'https://news.example.com/')

    expect(await tab.readStatus()).toEqual({
      tabId: tab.tabId,
      capture: 'none',
      reason: 'blocked-domain',
      host: 'news.example.com',
      effectiveRule: { domain: 'example.com', mode: 'block' },
      exactHostRule: { domain: 'news.example.com', mode: 'always-stream' },
    })
  })

  it('reports not-paired before pairing', async () => {
    const { service } = await harness.start()
    harness.grantWebsiteAccess()
    const tab = await openObservedTab(service, 'https://news.example.com/')

    expect(await tab.readStatus()).toMatchObject({
      capture: 'none',
      reason: 'not-paired',
      host: 'news.example.com',
    })
  })

  it.each([
    ['a private window', 'https://news.example.com/', true, 'private-tab', 'news.example.com'],
    ['a browser page', 'chrome://settings/', false, 'unsupported-url', null],
    [
      'a bank',
      'https://online.examplebank.com/accounts',
      false,
      'banking',
      'online.examplebank.com',
    ],
    ['a sign-in page', 'https://example.com/login', false, 'sign-in', 'example.com'],
  ])('reports why %s is skipped', async (_name, url, isIncognito, reason, host) => {
    const service = await pairedService()
    harness.grantWebsiteAccess()
    const tab = await openObservedTab(service, url, isIncognito)

    expect(await tab.readStatus()).toEqual({
      tabId: tab.tabId,
      capture: 'none',
      reason,
      host,
      effectiveRule: null,
      exactHostRule: null,
    })
  })

  it('reports paused first and missing website access when policy otherwise allows the page', async () => {
    const service = await pairedService()
    const tab = await openObservedTab(service, 'https://news.example.com/')

    expect(await tab.readStatus()).toMatchObject({
      capture: 'none',
      reason: 'website-access-missing',
    })

    await service.handleRequest({ type: 'passive/set-paused', paused: true })
    expect(await tab.readStatus()).toMatchObject({ capture: 'none', reason: 'paused' })
  })

  it('returns null tabStatus when the tab does not exist', async () => {
    const service = await pairedService()

    const reply = await service.handleRequest({ type: 'tab/status', tabId: 4242 })

    expect(reply.tabStatus).toBeNull()
    expect(reply.problem).toBeNull()
  })
})
