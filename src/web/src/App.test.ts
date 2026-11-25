import { mount } from '@vue/test-utils'
import { describe, expect, it, vi } from 'vitest'
import App from '@/App.vue'

describe('App', () => {
  it('shows the app name', () => {
    const wrapper = mount(App)

    expect(wrapper.get('h1').text()).toBe('Violet Evergarden')
  })

  it('toggles the capture tier summary from the button', async () => {
    const wrapper = mount(App)
    const toggle = wrapper.get('button')
    const controlledId = toggle.attributes('aria-controls')

    expect(controlledId).toBeTruthy()
    expect(toggle.attributes('aria-expanded')).toBe('false')
    expect(wrapper.find(`#${controlledId}`).exists()).toBe(false)

    await toggle.trigger('click')

    expect(toggle.attributes('aria-expanded')).toBe('true')
    const summary = wrapper.get(`#${controlledId}`)
    expect(summary.text()).toContain('Stream')
    expect(summary.text()).toContain('Vault')

    await toggle.trigger('click')

    expect(toggle.attributes('aria-expanded')).toBe('false')
    await vi.waitFor(() => {
      expect(wrapper.find(`#${controlledId}`).exists()).toBe(false)
    })
  })

  it('respects user reduced-motion preferences when toggling the tier summary', async () => {
    const matchMediaMock = (query: string): MediaQueryList => ({
      matches: query === '(prefers-reduced-motion: reduce)',
      media: query,
      onchange: null,
      addListener: () => {},
      removeListener: () => {},
      addEventListener: () => {},
      removeEventListener: () => {},
      dispatchEvent: () => false,
    })
    vi.stubGlobal('matchMedia', matchMediaMock)

    try {
      const wrapper = mount(App)
      const toggle = wrapper.get('button')

      await toggle.trigger('click')
      const controlledId = toggle.attributes('aria-controls')
      expect(wrapper.get(`#${controlledId}`).text()).toContain('Vault')

      await toggle.trigger('click')
      await vi.waitFor(() => {
        expect(wrapper.find(`#${controlledId}`).exists()).toBe(false)
      })
    } finally {
      vi.unstubAllGlobals()
    }
  })
})
