import { flushPromises } from '@vue/test-utils'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import {
  mountAppAt,
  restoreCredentials,
  sessionActive,
  sessionMissing,
  stubAuthApi,
  stubCredentials,
  stubSecureContext,
} from '@/test/authApp'

/** Waits until the router has settled on `path`. */
async function expectPath(router: { currentRoute: { value: { fullPath: string } } }, path: string) {
  await vi.waitFor(() => expect(router.currentRoute.value.fullPath).toBe(path))
}

describe('LoginView', () => {
  beforeEach(() => stubSecureContext())
  afterEach(() => {
    vi.unstubAllGlobals()
    restoreCredentials()
    document.body.innerHTML = ''
  })

  it('sends a signed-out owner to sign in and back to the page they asked for', async () => {
    const { requests } = stubAuthApi({
      'GET /api/auth/session': sessionMissing,
      'POST /api/auth/login': { status: 204 },
    })
    const { wrapper, router } = await mountAppAt('/security')

    expect(router.currentRoute.value.fullPath).toBe('/login?next=/security')
    expect(wrapper.get('h1').text()).toBe('Sign in')

    await wrapper.get('input#password').setValue('correct horse battery staple')
    await wrapper.get('form').trigger('submit')
    await expectPath(router, '/security')

    const login = requests.find((request) => request.path === '/api/auth/login')!
    expect(login.method).toBe('POST')
    expect(login.body).toEqual({ password: 'correct horse battery staple' })
    expect(login.referrerPolicy).toBe('no-referrer')
    expect(wrapper.get('h1').text()).toBe('Sign-in security')
  })

  it('asks for an authenticator code when TOTP is on', async () => {
    const { requests } = stubAuthApi({
      'GET /api/auth/session': sessionMissing,
      'POST /api/auth/login': { status: 202, json: { totpRequired: true } },
      'POST /api/auth/login/totp': { status: 204 },
    })
    const { wrapper, router } = await mountAppAt('/login')

    await wrapper.get('input#password').setValue('correct horse battery staple')
    await wrapper.get('form').trigger('submit')
    await vi.waitFor(() => expect(wrapper.find('input#totp-code').exists()).toBe(true))

    expect(wrapper.get('h1').text()).toBe('Enter your authenticator code')
    expect(document.activeElement?.id).toBe('totp-code')
    await wrapper.get('input#totp-code').setValue('012345')
    await wrapper.get('form').trigger('submit')
    await expectPath(router, '/')

    expect(requests.find((request) => request.path === '/api/auth/login/totp')?.body).toEqual({
      code: '012345',
    })
  })

  it('returns to the password step when the code is rejected', async () => {
    stubAuthApi({
      'GET /api/auth/session': sessionMissing,
      'POST /api/auth/login': { status: 202, json: { totpRequired: true } },
      'POST /api/auth/login/totp': { status: 401 },
    })
    const { wrapper } = await mountAppAt('/login')

    await wrapper.get('input#password').setValue('correct horse battery staple')
    await wrapper.get('form').trigger('submit')
    await vi.waitFor(() => expect(wrapper.find('input#totp-code').exists()).toBe(true))
    await wrapper.get('input#totp-code').setValue('999999')
    await wrapper.get('form').trigger('submit')

    await vi.waitFor(() => expect(wrapper.find('input#password').exists()).toBe(true))
    expect(wrapper.get('[role="alert"]').text()).toContain('That code wasn’t accepted')
  })

  it('explains a wrong password and a throttled retry', async () => {
    stubAuthApi({
      'GET /api/auth/session': sessionMissing,
      'POST /api/auth/login': [{ status: 401 }, { status: 429, headers: { 'Retry-After': '42' } }],
    })
    const { wrapper } = await mountAppAt('/login')

    await wrapper.get('input#password').setValue('wrong password value')
    await wrapper.get('form').trigger('submit')
    await flushPromises()
    expect(wrapper.get('[role="alert"]').text()).toBe('That password didn’t work.')

    await wrapper.get('form').trigger('submit')
    await flushPromises()
    expect(wrapper.get('[role="alert"]').text()).toBe('Too many attempts. Try again in 42 seconds.')
  })

  it('ignores a return path that leaves the app', async () => {
    stubAuthApi({
      'GET /api/auth/session': sessionMissing,
      'POST /api/auth/login': { status: 204 },
    })
    const { wrapper, router } = await mountAppAt('/login?next=//evil.example/steal')

    await wrapper.get('input#password').setValue('correct horse battery staple')
    await wrapper.get('form').trigger('submit')

    await expectPath(router, '/')
    expect(router.currentRoute.value.query).toEqual({})
  })

  it('signs in with a passkey and posts the assertion JSON', async () => {
    const assertionJson = {
      id: 'credential-id',
      rawId: 'credential-id',
      type: 'public-key',
      response: { clientDataJSON: 'e30', authenticatorData: 'AA', signature: 'AA' },
      clientExtensionResults: {},
    }
    const parsedOptions = { challenge: new ArrayBuffer(1) }
    const get = vi.fn<() => Promise<FakePublicKeyCredential>>(async () =>
      Object.assign(new FakePublicKeyCredential(), { assertionJson }),
    )
    vi.stubGlobal(
      'PublicKeyCredential',
      Object.assign(FakePublicKeyCredential, { parseRequestOptionsFromJSON: () => parsedOptions }),
    )
    stubCredentials({ get })
    const { requests } = stubAuthApi({
      'GET /api/auth/session': sessionMissing,
      'POST /api/auth/passkey/assert/options': {
        status: 200,
        json: { challenge: 'AQ', rpId: 'localhost', allowCredentials: [] },
      },
      'POST /api/auth/passkey/assert/verify': { status: 204 },
    })
    const { wrapper, router } = await mountAppAt('/login')

    await wrapper
      .findAll('button')
      .find((button) => button.text() === 'Sign in with a passkey')!
      .trigger('click')
    await expectPath(router, '/')

    expect(get).toHaveBeenCalledWith({ publicKey: parsedOptions })
    expect(
      requests.find((request) => request.path === '/api/auth/passkey/assert/verify')?.body,
    ).toEqual(assertionJson)
    expect(requests.some((request) => request.path === '/api/auth/login')).toBe(false)
  })

  it('shows a cancelled passkey prompt without leaving the page', async () => {
    vi.stubGlobal(
      'PublicKeyCredential',
      Object.assign(FakePublicKeyCredential, { parseRequestOptionsFromJSON: () => ({}) }),
    )
    stubCredentials({
      get: vi.fn<() => Promise<never>>(async () => {
        throw new DOMException('cancelled', 'NotAllowedError')
      }),
    })
    stubAuthApi({
      'GET /api/auth/session': sessionMissing,
      'POST /api/auth/passkey/assert/options': { status: 200, json: { challenge: 'AQ' } },
    })
    const { wrapper, router } = await mountAppAt('/login')

    await wrapper
      .findAll('button')
      .find((button) => button.text() === 'Sign in with a passkey')!
      .trigger('click')
    await flushPromises()

    expect(router.currentRoute.value.path).toBe('/login')
    expect(wrapper.get('[role="alert"]').text()).toBe(
      'The passkey request was cancelled or timed out.',
    )
  })

  it('sends a signed-in owner straight home', async () => {
    stubAuthApi({ 'GET /api/auth/session': sessionActive })
    const { router } = await mountAppAt('/login')

    expect(router.currentRoute.value.fullPath).toBe('/')
  })

  it('hides the sign-in form on an insecure page', async () => {
    stubSecureContext(false)
    stubAuthApi({ 'GET /api/auth/session': sessionMissing })
    const { wrapper } = await mountAppAt('/login')

    expect(wrapper.find('input#password').exists()).toBe(false)
    expect(wrapper.text()).toContain('A secure connection is required')
  })
})

/** Stands in for the browser's `PublicKeyCredential`, returning fixed JSON from `toJSON()`. */
class FakePublicKeyCredential {
  assertionJson: unknown = {}
  toJSON() {
    return this.assertionJson
  }
}
