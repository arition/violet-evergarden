import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { mountAppAt, sessionActive, stubAuthApi, stubSecureContext } from '@/test/authApp'

describe('HomeView', () => {
  beforeEach(() => {
    stubSecureContext()
    stubAuthApi({ 'GET /api/auth/session': sessionActive })
  })
  afterEach(() => {
    vi.unstubAllGlobals()
    document.body.innerHTML = ''
  })

  it('shows the app name and a link to sign-in security', async () => {
    const { wrapper } = await mountAppAt('/')

    expect(wrapper.get('h1').text()).toBe('Violet Evergarden')
    expect(wrapper.get('a[href="/security"]').text()).toBe('Sign-in security')
  })

  it('toggles the capture tier summary from the button', async () => {
    const { wrapper } = await mountAppAt('/')
    const toggle = wrapper.get('button[aria-controls]')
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
    const { wrapper } = await mountAppAt('/')
    const toggle = wrapper.get('button[aria-controls]')

    await toggle.trigger('click')
    const controlledId = toggle.attributes('aria-controls')
    expect(wrapper.get(`#${controlledId}`).text()).toContain('Vault')

    await toggle.trigger('click')
    await vi.waitFor(() => {
      expect(wrapper.find(`#${controlledId}`).exists()).toBe(false)
    })
  })
})
