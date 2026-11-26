import { mount } from '@vue/test-utils'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { fakeBrowser } from 'wxt/testing/fake-browser'
import type { BackgroundService } from '@/background/backgroundService'
import { BackgroundHarness, serverOrigin } from '@/test/backgroundHarness'
import { webpageCapture } from '@/test/captureFixtures'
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

    await vi.waitFor(() => expect(wrapper.text()).toContain('Not connected to a server'))
    wrapper.unmount()
  })

  it('shows the connected server and captures waiting to send', async () => {
    await harness.pair(service)
    harness.server.captureMode = 'offline'
    await service.queueCapture(webpageCapture(1))
    await service.resume()

    const wrapper = mount(PopupApp)

    await vi.waitFor(() => expect(wrapper.text()).toContain(`Connected to ${serverOrigin}`))
    expect(wrapper.text()).toContain('1 capture waiting to send')
    wrapper.unmount()
  })
})

describe('PopupApp passive capture', () => {
  it('says whether passive capture is on, waiting for website access or paused', async () => {
    await harness.pair(service)
    const withoutAccess = mount(PopupApp)
    await vi.waitFor(() =>
      expect(withoutAccess.text()).toContain('Passive capture needs website access in settings'),
    )
    withoutAccess.unmount()

    harness.grantWebsiteAccess()
    const wrapper = mount(PopupApp)
    await vi.waitFor(() => expect(wrapper.text()).toContain('Passive capture on'))
    wrapper.unmount()

    await service.handleRequest({ type: 'passive/set-paused', paused: true })
    const paused = mount(PopupApp)
    await vi.waitFor(() => expect(paused.text()).toContain('Passive capture paused'))
    paused.unmount()
  })
})
