import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { fakeBrowser } from 'wxt/testing/fake-browser'
import { isBackgroundRequest } from '@/lib/backgroundMessages'
import { maxDomainRules } from '@/lib/passiveCapturePolicy'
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
    })
  })

  it('pauses capture when the stored settings are malformed', async () => {
    const service = await pairedService()
    await fakeBrowser.storage.local.set({
      'violet:passiveCapture': { paused: false, rules: [{ domain: 'example.com', mode: 'allow' }] },
    })

    expect((await service.status()).passiveCapture).toEqual({ paused: true, rules: [] })
    expect(await service.passiveCaptureFor(normalTab('https://news.example.com/'))).toEqual({
      capture: 'none',
      reason: 'paused',
    })
  })

  it.each([
    { type: 'passive/set-paused', paused: 'yes' },
    { type: 'passive/set-rule', domain: 'example.com', mode: 'allow' },
    { type: 'passive/set-rule', mode: 'block' },
    { type: 'passive/remove-rule', domain: 42 },
  ])('rejects the malformed message %j', (message) => {
    expect(isBackgroundRequest(message)).toBe(false)
  })
})
