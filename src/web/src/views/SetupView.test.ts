import { flushPromises } from '@vue/test-utils'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { mountAppAt, sessionMissing, stubAuthApi, stubSecureContext } from '@/test/authApp'

/** Synthetic 64-character hexadecimal setup token. */
const setupToken = 'a1'.repeat(32)

describe('SetupView', () => {
  beforeEach(() => stubSecureContext())
  afterEach(() => {
    vi.unstubAllGlobals()
    document.body.innerHTML = ''
  })

  it('is linked from sign-in', async () => {
    stubAuthApi({ 'GET /api/auth/session': sessionMissing })
    const { wrapper, router } = await mountAppAt('/login')

    await wrapper.get('a[href="/setup"]').trigger('click')
    await vi.waitFor(() => expect(router.currentRoute.value.path).toBe('/setup'))
    expect(wrapper.get('h1').text()).toBe('Set up Violet')
  })

  it('creates the owner with the token in a header only', async () => {
    const { requests } = stubAuthApi({
      'GET /api/auth/session': sessionMissing,
      'POST /api/auth/setup': { status: 204 },
    })
    const { wrapper, router } = await mountAppAt('/setup')

    await wrapper.get('input#setup-token').setValue(setupToken)
    await wrapper.get('input#new-password').setValue('a long first owner password')
    await wrapper.get('form').trigger('submit')
    await vi.waitFor(() => expect(router.currentRoute.value.path).toBe('/security'))

    const setup = requests.find((request) => request.path === '/api/auth/setup')!
    expect(setup.headers.get('X-Violet-Setup-Token')).toBe(setupToken)
    expect(setup.body).toEqual({ password: 'a long first owner password' })
    expect(setup.url).not.toContain(setupToken)
    expect(setup.referrerPolicy).toBe('no-referrer')
  })

  it('explains a refused setup', async () => {
    stubAuthApi({
      'GET /api/auth/session': sessionMissing,
      'POST /api/auth/setup': { status: 403 },
    })
    const { wrapper, router } = await mountAppAt('/setup')

    await wrapper.get('input#setup-token').setValue(setupToken)
    await wrapper.get('input#new-password').setValue('a long first owner password')
    await wrapper.get('form').trigger('submit')
    await flushPromises()

    expect(router.currentRoute.value.path).toBe('/setup')
    expect(wrapper.get('[role="alert"]').text()).toContain('Setup was refused')
  })
})
