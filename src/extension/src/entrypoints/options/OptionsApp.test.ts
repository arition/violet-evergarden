import { flushPromises, mount } from '@vue/test-utils'
import type { VueWrapper } from '@vue/test-utils'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { fakeBrowser } from 'wxt/testing/fake-browser'
import type { BackgroundService } from '@/background/backgroundService'
import { BackgroundHarness, serverOrigin } from '@/test/backgroundHarness'
import { installDialogMethods } from '@/test/dialogStub'
import { imageCapture, webpageCapture } from '@/test/captureFixtures'
import {
  fixtureApprovalCode,
  fixtureDeviceToken,
  fixtureManualToken,
} from '@/test/fakeVioletServer'
import OptionsApp from './OptionsApp.vue'

let harness: BackgroundHarness
let service: BackgroundService
let wrapper: VueWrapper | undefined

beforeEach(async () => {
  installDialogMethods()
  fakeBrowser.reset()
  vi.useFakeTimers({ toFake: ['setInterval', 'clearInterval'] })
  harness = new BackgroundHarness()
  service = (await harness.start()).service
  harness.connectPages(service)
})

afterEach(() => {
  wrapper?.unmount()
  wrapper = undefined
  vi.useRealTimers()
  vi.restoreAllMocks()
})

async function mountSettings() {
  wrapper = mount(OptionsApp, { attachTo: document.body })
  await vi.waitFor(() => expect(wrapper?.find('h2').exists()).toBe(true))
  return wrapper
}

/** Finds a button by the start of its text, failing the test if it is missing. */
function findButton(settings: VueWrapper, label: string) {
  const button = settings.findAll('button').find((candidate) => candidate.text().startsWith(label))
  if (button === undefined) {
    throw new Error(`No button labelled ${label}`)
  }
  return button
}

/** Answers the open confirmation dialog with the button that has this exact label. */
async function answerDialog(settings: VueWrapper, label: string) {
  const dialog = settings.find('dialog[open]')
  const button = dialog.findAll('button').find((candidate) => candidate.text() === label)
  if (button === undefined) {
    throw new Error(`No open dialog with a ${label} button`)
  }
  await button.trigger('click')
}

/** Lets the page's five-second refresh run once and settle. */
async function refreshOnce() {
  vi.advanceTimersByTime(5_000)
  await flushPromises()
}

describe('OptionsApp pairing', () => {
  it('pairs with the server once the owner approves the request', async () => {
    const settings = await mountSettings()
    expect(settings.get('h2').text()).toBe('Connect to your server')

    await settings.get('#server-url').setValue('violet.example.test')
    await settings.get('#device-name').setValue('Work laptop')
    await settings.get('form').trigger('submit')

    expect(fakeBrowser.permissions.request).toHaveBeenCalledWith({
      origins: [`${serverOrigin}/*`],
    })
    await vi.waitFor(() => expect(settings.text()).toContain(fixtureApprovalCode))
    expect(settings.text()).toContain('Waiting for approval')
    expect(document.activeElement?.textContent).toContain('Approve this browser in Violet')

    harness.server.isApproved = true
    harness.now += 5_000
    await refreshOnce()

    await vi.waitFor(() => expect(settings.get('h2').text()).toBe('Connected server'))
    expect(settings.text()).toContain(serverOrigin)
    expect(settings.text()).toContain('Test browser')
    expect(settings.html()).not.toContain(fixtureDeviceToken)
  })

  it('explains a plain HTTP address without asking for access or contacting it', async () => {
    const settings = await mountSettings()

    await settings.get('#server-url').setValue('http://violet.example.test')
    await settings.get('form').trigger('submit')

    expect(settings.text()).toContain('Violet only pairs over HTTPS')
    expect(settings.get('#server-url').attributes('aria-invalid')).toBe('true')
    expect(document.activeElement?.id).toBe('server-url')
    expect(fakeBrowser.permissions.request).not.toHaveBeenCalled()
    expect(harness.server.requests).toEqual([])
  })

  it('does not contact the server when the owner declines access', async () => {
    vi.mocked(fakeBrowser.permissions.request).mockResolvedValue(false as never)
    const settings = await mountSettings()

    await settings.get('#server-url').setValue(serverOrigin)
    await settings.get('form').trigger('submit')

    await vi.waitFor(() =>
      expect(settings.text()).toContain(
        `Allow access to ${serverOrigin} so the extension can reach your server.`,
      ),
    )
    expect(harness.server.requests).toEqual([])
  })

  it('connects with a manual token after the server accepts it', async () => {
    const settings = await mountSettings()

    await settings.get('#server-url').setValue(serverOrigin)
    await settings.get('#method-token').setValue(true)
    const tokenInput = settings.get('#device-token')
    expect(tokenInput.attributes('type')).toBe('password')
    await findButton(settings, 'Show').trigger('click')
    expect(tokenInput.attributes('type')).toBe('text')
    await tokenInput.setValue(fixtureManualToken)
    expect(settings.get('button[type="submit"]').text()).toBe('Verify and save token')
    await settings.get('form').trigger('submit')

    await vi.waitFor(() => expect(settings.get('h2').text()).toBe('Connected server'))
    expect(settings.html()).not.toContain(fixtureManualToken)
  })

  it('copies the pending pairing code to the clipboard', async () => {
    const writeText = vi.fn<(text: string) => Promise<void>>().mockResolvedValue(undefined)
    Object.defineProperty(navigator, 'clipboard', {
      value: { writeText },
      configurable: true,
    })
    const settings = await mountSettings()

    await settings.get('#server-url').setValue(serverOrigin)
    await settings.get('form').trigger('submit')
    await vi.waitFor(() => expect(settings.text()).toContain(fixtureApprovalCode))

    await findButton(settings, 'Copy').trigger('click')
    await flushPromises()

    expect(writeText).toHaveBeenCalledWith(fixtureApprovalCode)
    expect(settings.text()).toContain('Copied')
  })

  it('disconnects only after the owner confirms', async () => {
    await harness.pair(service)
    const settings = await mountSettings()
    expect(settings.get('h2').text()).toBe('Connected server')

    await findButton(settings, 'Disconnect').trigger('click')
    await answerDialog(settings, 'Cancel')
    await flushPromises()
    expect((await service.status()).connection).not.toBeNull()

    await findButton(settings, 'Disconnect').trigger('click')
    await answerDialog(settings, 'Disconnect')

    await vi.waitFor(() => expect(settings.get('h2').text()).toBe('Connect to your server'))
    expect((await service.status()).connection).toBeNull()
    expect(harness.grantedOrigins.has(`${serverOrigin}/*`)).toBe(false)
  })

  it('asks the owner to pair again after the server rejects the token', async () => {
    await harness.pair(service)
    harness.server.revoke(fixtureDeviceToken)
    await service.queueCapture(webpageCapture(1))
    await service.resume()

    const settings = await mountSettings()

    expect(settings.get('h2').text()).toBe('Connect to your server')
    expect(settings.text()).toContain('no longer accepts this browser’s token')
    expect((settings.get('#server-url').element as HTMLInputElement).value).toBe(serverOrigin)
  })
})

describe('OptionsApp outbox', () => {
  it('shows captures waiting for an unreachable server and sends them on request', async () => {
    await harness.pair(service)
    harness.server.captureMode = 'offline'
    await service.queueCapture(webpageCapture(1))
    await service.queueCapture(imageCapture(2))
    await service.resume()

    const settings = await mountSettings()
    expect(settings.text()).toContain('2 captures')
    expect(settings.text()).toContain('The server can’t be reached')

    harness.server.captureMode = 'online'
    await findButton(settings, 'Send now').trigger('click')

    await vi.waitFor(() =>
      expect(harness.server.acceptedCaptures).toMatchObject([
        webpageCapture(1).request,
        imageCapture(2).request,
      ]),
    )
    await vi.waitFor(() => expect(settings.text()).not.toContain('can’t be reached'))
    expect(settings.text()).toContain('0 of 500 captures')
  })

  it('retries only conflicts on request and lets the owner discard other refusals', async () => {
    await harness.pair(service)
    harness.server.captureStatusByPath.set('/api/ingest/image', 400)
    harness.server.captureMode = 409
    await service.queueCapture(imageCapture(1))
    await service.queueCapture({
      kind: 'webpage',
      request: {
        tier: 'Vault',
        url: 'https://example.com/page',
        htmlSnapshot: '<p>Saved</p>',
        visualSnapshot: btoa('screenshot'),
      },
    })
    await service.resume()
    const original = harness.captureRequests().at(-1)?.body
    harness.server.captureMode = 'online'
    await service.deliverNow()
    expect(harness.captureRequests()).toHaveLength(2)

    const settings = await mountSettings()
    expect(settings.text()).toContain('screenshot')
    await findButton(settings, 'Retry conflicts').trigger('click')
    await vi.waitFor(() => expect(settings.text()).not.toContain('Retry conflicts'))
    expect(harness.server.acceptedCaptures).toEqual([original])
    expect(harness.captureRequests()).toHaveLength(3)
    expect(settings.text()).toContain('The server found the capture invalid: 1 capture')
    expect(settings.text()).not.toContain('private server detail')

    await findButton(settings, 'Discard 1 capture').trigger('click')
    expect(settings.get('dialog[open] h1').text()).toBe('Discard 1 capture?')
    await answerDialog(settings, 'Discard')

    await vi.waitFor(() => expect(settings.text()).not.toContain('Refused by the server'))
    expect(settings.text()).toContain('0 of 500 captures')
  })

  it('sends captures from an earlier connection only when the owner chooses to', async () => {
    await harness.pair(service)
    harness.server.revoke(fixtureDeviceToken)
    await service.queueCapture(webpageCapture(1))
    await service.resume()
    await service.handleRequest({
      type: 'token/save',
      serverUrl: serverOrigin,
      deviceName: 'Test browser',
      token: fixtureManualToken,
    })

    const settings = await mountSettings()
    expect(settings.text()).toContain(`1 capture for ${serverOrigin}`)
    expect(harness.server.acceptedCaptures).toEqual([])

    await findButton(settings, 'Send with this connection').trigger('click')

    await vi.waitFor(() =>
      expect(harness.server.acceptedCaptures).toMatchObject([webpageCapture(1).request]),
    )
    await vi.waitFor(() =>
      expect(settings.text()).not.toContain('Queued under an earlier connection'),
    )
  })
})

describe('OptionsApp passive capture', () => {
  const article = { url: 'https://news.example.com/story', incognito: false }

  /** Waits until the page has finished its last request and enabled its controls again. */
  async function waitUntilIdle(settings: VueWrapper) {
    await vi.waitFor(() =>
      expect(findButton(settings, 'Add rule').attributes('disabled')).toBeUndefined(),
    )
  }

  function submitRule(settings: VueWrapper) {
    return settings.get('form[aria-labelledby="domain-rules-heading"]').trigger('submit')
  }

  it('pauses and resumes passive capture from the switch', async () => {
    await harness.pair(service)
    const settings = await mountSettings()
    const pause = settings.get('[role="switch"]')
    expect(pause.element.closest('label')?.textContent).toContain(
      'Pause passive capture everywhere',
    )
    expect((pause.element as HTMLInputElement).checked).toBe(false)

    await pause.setValue(true)
    await vi.waitFor(async () =>
      expect(await service.passiveCaptureFor(article)).toEqual({
        capture: 'none',
        reason: 'paused',
      }),
    )

    await waitUntilIdle(settings)
    expect((pause.element as HTMLInputElement).checked).toBe(true)
    await pause.setValue(false)
    await vi.waitFor(async () =>
      expect((await service.passiveCaptureFor(article)).capture).toBe('pages-and-images'),
    )
  })

  it('asks the browser for website access from a click and gives it back', async () => {
    await harness.pair(service)
    const settings = await mountSettings()
    expect(settings.text()).toContain('Passive capture needs your browser’s permission')

    await findButton(settings, 'Allow access to websites').trigger('click')
    await vi.waitFor(() => expect(settings.text()).toContain('Remove website access'))
    expect(fakeBrowser.permissions.request).toHaveBeenCalledWith({
      origins: ['http://*/*', 'https://*/*'],
    })
    expect((await service.status()).websiteAccess).toBe(true)
    // The pause switch is separate from the browser grant.
    expect((settings.get('[role="switch"]').element as HTMLInputElement).checked).toBe(false)

    await findButton(settings, 'Remove website access').trigger('click')
    await vi.waitFor(() => expect(settings.text()).toContain('Allow access to websites'))
    expect((await service.status()).websiteAccess).toBe(false)
    // The single server origin stays granted, so queued captures can still be sent.
    expect(harness.grantedOrigins.has(`${serverOrigin}/*`)).toBe(true)
  })

  it('explains when the browser refuses website access', async () => {
    vi.mocked(fakeBrowser.permissions.request).mockResolvedValue(false as never)
    const settings = await mountSettings()

    await findButton(settings, 'Allow access to websites').trigger('click')

    await vi.waitFor(() =>
      expect(settings.get('[role="alert"]').text()).toContain(
        'The browser didn’t allow access to websites',
      ),
    )
  })

  it('lists the built-in exclusions and says they are not exhaustive', async () => {
    const settings = await mountSettings()

    expect(settings.text()).toContain('Private and incognito windows')
    expect(settings.text()).toContain('Banks and payment services')
    expect(settings.text()).toContain('can miss a site')
    expect(settings.text()).toContain('Passive capture starts once this browser is paired.')
  })

  it('adds a Pages Only rule, changes it and removes it', async () => {
    await harness.pair(service)
    const settings = await mountSettings()
    expect(settings.text()).toContain('No domain rules yet.')

    await settings.get('#rule-domain').setValue('https://News.Example.com/today')
    await settings.get('#rule-mode').setValue('pages-only')
    await submitRule(settings)

    await vi.waitFor(() =>
      expect(settings.find('[aria-label="Rule for news.example.com"]').exists()).toBe(true),
    )
    await waitUntilIdle(settings)
    const ruleSelect = settings.get('[aria-label="Rule for news.example.com"]')
    expect((ruleSelect.element as HTMLSelectElement).value).toBe('pages-only')
    expect((settings.get('#rule-domain').element as HTMLInputElement).value).toBe('')
    expect((await service.passiveCaptureFor(article)).capture).toBe('pages')

    await ruleSelect.setValue('block')
    await vi.waitFor(async () =>
      expect(await service.passiveCaptureFor(article)).toEqual({
        capture: 'none',
        reason: 'blocked-domain',
      }),
    )
    await waitUntilIdle(settings)

    await findButton(settings, 'Remove').trigger('click')
    await vi.waitFor(() => expect(settings.text()).toContain('No domain rules yet.'))
    expect(document.activeElement?.id).toBe('rule-domain')
    expect((await service.passiveCaptureFor(article)).capture).toBe('pages-and-images')
  })

  it('explains a domain it cannot read without saving a rule', async () => {
    const settings = await mountSettings()

    await settings.get('#rule-domain').setValue('not a domain')
    await submitRule(settings)

    expect(settings.text()).toContain('Enter a domain such as example.com, or an IP address.')
    expect(settings.get('#rule-domain').attributes('aria-invalid')).toBe('true')
    expect(document.activeElement?.id).toBe('rule-domain')
    expect((await service.status()).passiveCapture.rules).toEqual([])
  })
})
