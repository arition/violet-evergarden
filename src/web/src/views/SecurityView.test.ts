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

/** Synthetic Base32 TOTP secret for the enrollment fixtures. */
const totpSecret = 'JBSWY3DPEHPK3PXPJBSWY3DPEHPK3PXP'

/** Finds a button by its visible text. */
function buttonNamed(wrapper: Awaited<ReturnType<typeof mountAppAt>>['wrapper'], text: string) {
  const button = wrapper.findAll('button').find((candidate) => candidate.text() === text)
  if (button === undefined) {
    throw new Error(`No button named ${text}`)
  }
  return button
}

describe('SecurityView', () => {
  beforeEach(() => stubSecureContext())
  afterEach(() => {
    vi.unstubAllGlobals()
    restoreCredentials()
    document.body.innerHTML = ''
  })

  it('enrolls an authenticator app', async () => {
    const { requests } = stubAuthApi({
      'GET /api/auth/session': sessionActive,
      'POST /api/auth/totp/start': { status: 200, json: { secret: totpSecret } },
      'POST /api/auth/totp/confirm': { status: 204 },
    })
    const { wrapper } = await mountAppAt('/security')

    await wrapper.get('input#totp-password').setValue('correct horse battery staple')
    await wrapper.get('form[aria-labelledby="totp-heading"]').trigger('submit')
    await vi.waitFor(() => expect(wrapper.find('input#totp-confirm-code').exists()).toBe(true))

    expect(wrapper.text()).toContain(totpSecret)
    expect(wrapper.text()).toContain(
      `otpauth://totp/Violet%20Evergarden:owner?secret=${totpSecret}`,
    )
    const writeText = vi.fn<(text: string) => Promise<void>>(async () => {})
    Object.defineProperty(navigator, 'clipboard', {
      value: { writeText },
      configurable: true,
    })
    try {
      await wrapper.get('button[aria-label="Copy Setup key"]').trigger('click')
      await flushPromises()
      expect(writeText).toHaveBeenCalledWith(totpSecret)
      expect(wrapper.text()).toContain('Copied')
    } finally {
      Reflect.deleteProperty(navigator, 'clipboard')
    }
    await wrapper.get('input#totp-confirm-code').setValue('123456')
    await wrapper.get('form[aria-labelledby="totp-heading"]').trigger('submit')
    await vi.waitFor(() => expect(wrapper.text()).toContain('Authenticator codes are on.'))
    expect(document.activeElement?.textContent).toContain('Authenticator codes are on.')

    expect(wrapper.text()).not.toContain(totpSecret)
    expect(requests.map((request) => request.body).filter(Boolean)).toEqual([
      { password: 'correct horse battery staple' },
      { code: '123456' },
    ])
  })

  it('discards the key after a rejected confirmation code', async () => {
    stubAuthApi({
      'GET /api/auth/session': sessionActive,
      'POST /api/auth/totp/start': { status: 200, json: { secret: totpSecret } },
      'POST /api/auth/totp/confirm': { status: 401 },
    })
    const { wrapper } = await mountAppAt('/security')

    await wrapper.get('input#totp-password').setValue('correct horse battery staple')
    await wrapper.get('form[aria-labelledby="totp-heading"]').trigger('submit')
    await vi.waitFor(() => expect(wrapper.find('input#totp-confirm-code').exists()).toBe(true))
    await wrapper.get('input#totp-confirm-code').setValue('000000')
    await wrapper.get('form[aria-labelledby="totp-heading"]').trigger('submit')

    await vi.waitFor(() => expect(wrapper.find('input#totp-password').exists()).toBe(true))
    expect(wrapper.text()).not.toContain(totpSecret)
    expect(wrapper.get('[role="alert"]').text()).toContain('this key was discarded')
  })

  it('reports that authenticator codes are already on', async () => {
    stubAuthApi({
      'GET /api/auth/session': sessionActive,
      'POST /api/auth/totp/start': { status: 409 },
    })
    const { wrapper } = await mountAppAt('/security')

    await wrapper.get('input#totp-password').setValue('correct horse battery staple')
    await wrapper.get('form[aria-labelledby="totp-heading"]').trigger('submit')

    await vi.waitFor(() =>
      expect(wrapper.text()).toContain('Authenticator codes are already on for this account.'),
    )
  })

  it('sends the owner to sign in when the session ended', async () => {
    stubAuthApi({
      'GET /api/auth/session': [sessionActive, sessionMissing],
      'POST /api/auth/totp/start': { status: 401 },
    })
    const { wrapper, router } = await mountAppAt('/security')

    await wrapper.get('input#totp-password').setValue('correct horse battery staple')
    await wrapper.get('form[aria-labelledby="totp-heading"]').trigger('submit')

    await vi.waitFor(() => expect(router.currentRoute.value.fullPath).toBe('/login?next=/security'))
  })

  it('registers a passkey after rechecking the password and code', async () => {
    const creationOptions = {
      rp: { id: 'localhost', name: 'Violet Evergarden' },
      user: { id: 'AQ', name: 'owner', displayName: 'Violet Owner' },
      challenge: 'AQ',
      pubKeyCredParams: [{ type: 'public-key', alg: -7 }],
    }
    const registrationJson = {
      id: 'new-credential',
      rawId: 'new-credential',
      type: 'public-key',
      response: { clientDataJSON: 'e30', attestationObject: 'AA' },
      clientExtensionResults: {},
    }
    const parsedOptions = { challenge: new ArrayBuffer(1) }
    class FakePublicKeyCredential {
      static parseCreationOptionsFromJSON = () => parsedOptions
      toJSON() {
        return registrationJson
      }
    }
    vi.stubGlobal('PublicKeyCredential', FakePublicKeyCredential)
    const create = vi.fn<() => Promise<FakePublicKeyCredential>>(
      async () => new FakePublicKeyCredential(),
    )
    stubCredentials({ get: vi.fn<() => Promise<never>>(), create })
    const { requests } = stubAuthApi({
      'GET /api/auth/session': sessionActive,
      'POST /api/auth/passkey/register/options': { status: 200, json: creationOptions },
      'POST /api/auth/passkey/register/verify': { status: 204 },
    })
    const { wrapper } = await mountAppAt('/security')

    await wrapper.get('input#passkey-password').setValue('correct horse battery staple')
    await wrapper.get('input#passkey-totp-code').setValue('654321')
    await wrapper.get('form[aria-labelledby="passkey-heading"]').trigger('submit')
    await vi.waitFor(() => expect(wrapper.text()).toContain('Passkey added.'))

    expect(create).toHaveBeenCalledWith({ publicKey: parsedOptions })
    const options = requests.find((request) => request.path.endsWith('/register/options'))!
    expect(options.body).toEqual({ password: 'correct horse battery staple', totpCode: '654321' })
    const verify = requests.find((request) => request.path.endsWith('/register/verify'))!
    expect(verify.body).toEqual(registrationJson)
  })

  it('explains the passkey limit', async () => {
    vi.stubGlobal('PublicKeyCredential', class {})
    stubCredentials({ get: vi.fn<() => Promise<never>>(), create: vi.fn<() => Promise<never>>() })
    stubAuthApi({
      'GET /api/auth/session': sessionActive,
      'POST /api/auth/passkey/register/options': { status: 409 },
    })
    const { wrapper } = await mountAppAt('/security')

    await wrapper.get('input#passkey-password').setValue('correct horse battery staple')
    await wrapper.get('form[aria-labelledby="passkey-heading"]').trigger('submit')
    await flushPromises()

    expect(wrapper.get('[role="alert"]').text()).toContain('already has 16 passkeys')
  })

  it('signs out and returns to sign-in', async () => {
    const { requests } = stubAuthApi({
      'GET /api/auth/session': sessionActive,
      'POST /api/auth/logout': { status: 204 },
    })
    const { wrapper, router } = await mountAppAt('/security')

    await buttonNamed(wrapper, 'Sign out').trigger('click')

    await vi.waitFor(() => expect(router.currentRoute.value.path).toBe('/login'))
    expect(requests.some((request) => request.path === '/api/auth/logout')).toBe(true)
  })
})
