import { mount } from '@vue/test-utils'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { fakeBrowser } from 'wxt/testing/fake-browser'
import type { BackgroundService } from '@/background/backgroundService'
import { BackgroundHarness, serverOrigin } from '@/test/backgroundHarness'
import { webpageCapture } from '@/test/captureFixtures'
import { VaultPageHarness } from '@/test/vaultPageHarness'
import PopupApp from './PopupApp.vue'

let harness: BackgroundHarness
let service: BackgroundService

beforeEach(async () => {
  fakeBrowser.reset()
  harness = new BackgroundHarness()
  service = (await harness.start()).service
  harness.connectPages(service)
})

afterEach(() => {
  vi.restoreAllMocks()
})

describe('PopupApp', () => {
  it('renders the extension title and purpose copy', () => {
    const wrapper = mount(PopupApp)

    expect(wrapper.get('h1').text()).toBe('Violet Evergarden')
    expect(wrapper.text()).toContain(
      'Save the webpages and images you browse to your self-hosted memory.',
    )
    wrapper.unmount()
  })

  it('says when the extension is not connected to a server', async () => {
    const wrapper = mount(PopupApp)

    await vi.waitFor(() => expect(wrapper.text()).toContain('Not connected'))
    wrapper.unmount()
  })

  it('shows the connected server and captures waiting to send', async () => {
    await harness.pair(service)
    harness.server.captureMode = 'offline'
    await service.queueCapture(webpageCapture(1))
    await service.resume()

    const wrapper = mount(PopupApp)

    await vi.waitFor(() => expect(wrapper.text()).toContain(`Connected to ${serverOrigin}`))
    expect(wrapper.text()).toContain('1 waiting to send')
    wrapper.unmount()
  })
})

describe('PopupApp passive capture', () => {
  it('says whether passive capture is on, waiting for website access or paused', async () => {
    await harness.pair(service)
    const withoutAccess = mount(PopupApp)
    await vi.waitFor(() =>
      expect(withoutAccess.text()).toContain('Passive capture needs access to websites.'),
    )
    withoutAccess.unmount()

    harness.grantWebsiteAccess()
    const wrapper = mount(PopupApp)
    await vi.waitFor(() => expect(wrapper.find('[role="switch"]').exists()).toBe(true))
    expect((wrapper.get('[role="switch"]').element as HTMLInputElement).checked).toBe(true)
    expect(wrapper.text()).not.toContain('Passive capture needs access to websites.')
    wrapper.unmount()

    await service.handleRequest({ type: 'passive/set-paused', paused: true })
    const paused = mount(PopupApp)
    await vi.waitFor(() => expect(paused.find('[role="switch"]').exists()).toBe(true))
    expect((paused.get('[role="switch"]').element as HTMLInputElement).checked).toBe(false)
    paused.unmount()
  })
})

describe('PopupApp Save to Vault', () => {
  it('saves the current page with tags and notes and says it is queued', async () => {
    const page = new VaultPageHarness()
    await harness.pair(service)
    await page.openTab({ title: 'Synthetic harbour article' })
    document.body.insertAdjacentHTML('beforeend', '<article><h1>Harbour</h1></article>')
    const wrapper = mount(PopupApp, { attachTo: document.body })

    await vi.waitFor(() => expect(wrapper.text()).toContain('Synthetic harbour article'))
    harness.server.captureMode = 'offline'
    await wrapper.get('#vault-tags').setValue('harbour, dawn,  harbour ')
    await wrapper.get('#vault-notes').setValue('Read on the train')
    await wrapper.get('form').trigger('submit')

    await vi.waitFor(() =>
      expect(wrapper.findAll('[role="status"]').at(-1)?.text()).toBe(
        'Saved. It goes to Vault as soon as the server answers.',
      ),
    )
    await vi.waitFor(() => expect(wrapper.text()).toContain('1 waiting to send'))
    harness.server.captureMode = 'online'
    await service.deliverNow()
    await vi.waitFor(() => expect(harness.server.acceptedCaptures).toHaveLength(1))
    expect(harness.server.acceptedCaptures[0]).toMatchObject({
      tier: 'Vault',
      tags: ['harbour', 'dawn'],
      notes: 'Read on the train',
    })
    expect((wrapper.get('#vault-tags').element as HTMLInputElement).value).toBe('')
    wrapper.unmount()
  })

  it('keeps the owner on the form when there are too many tags', async () => {
    const page = new VaultPageHarness()
    await harness.pair(service)
    await page.openTab()
    const wrapper = mount(PopupApp, { attachTo: document.body })

    await vi.waitFor(() => expect(wrapper.find('#vault-tags').exists()).toBe(true))
    const tags = Array.from({ length: 33 }, (_, index) => `tag ${index}`).join(',')
    await wrapper.get('#vault-tags').setValue(tags)
    await wrapper.get('form').trigger('submit')

    expect(wrapper.text()).toContain('Use up to 32 tags of up to 256 characters each.')
    expect(wrapper.get('#vault-tags').attributes('aria-invalid')).toBe('true')
    expect(document.activeElement).toBe(wrapper.get('#vault-tags').element)
    expect(page.injections).toEqual([])
    wrapper.unmount()
  })

  it('rejects tags and notes containing null characters before saving', async () => {
    const page = new VaultPageHarness()
    await harness.pair(service)
    await page.openTab()
    const wrapper = mount(PopupApp, { attachTo: document.body })

    await vi.waitFor(() => expect(wrapper.find('#vault-tags').exists()).toBe(true))
    await wrapper.get('#vault-tags').setValue('clean, bad\0tag')
    await wrapper.get('form').trigger('submit')
    expect(wrapper.get('#vault-tags').attributes('aria-invalid')).toBe('true')

    await wrapper.get('#vault-tags').setValue('clean')
    await wrapper.get('#vault-notes').setValue('bad\0note')
    await wrapper.get('form').trigger('submit')
    expect(wrapper.text()).toContain('Notes can’t contain null characters.')
    expect(page.injections).toEqual([])
    wrapper.unmount()
  })

  it('explains why a private window can’t be saved', async () => {
    const page = new VaultPageHarness()
    await harness.pair(service)
    await page.openTab({ incognito: true })
    const wrapper = mount(PopupApp)

    await vi.waitFor(() =>
      expect(wrapper.text()).toContain('Pages in private windows aren’t saved.'),
    )
    expect(wrapper.find('form').exists()).toBe(false)
    wrapper.unmount()
  })
})
