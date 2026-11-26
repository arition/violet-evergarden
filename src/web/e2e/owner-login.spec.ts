import { expect, test } from '@playwright/test'
import { mockAuthApi } from './authApiMock.ts'
import { mockLibraryApi } from './libraryApiMock.ts'
import { addVirtualAuthenticator, readClientData } from './virtualAuthenticator.ts'

/** Synthetic fixture password; no real credential is used. */
const ownerPassword = 'fixture password for e2e only'

test.describe('owner sign-in', () => {
  test('signs in with a password and an authenticator code using the keyboard', async ({
    page,
    baseURL,
  }) => {
    const requests = await mockAuthApi(page, {
      'GET /api/auth/session': { status: 401 },
      'POST /api/auth/login': { status: 202, json: { totpRequired: true } },
      'POST /api/auth/login/totp': { status: 204 },
    })

    await page.goto('/security')
    await expect(page).toHaveURL('/login?next=/security')
    await expect(page).toHaveTitle('Sign in · Violet Evergarden')

    const password = page.getByLabel('Password', { exact: true })
    await expect(password).toBeFocused()
    await password.fill(ownerPassword)
    await password.press('Enter')

    const code = page.getByLabel('Authenticator code')
    await expect(page.getByRole('heading', { name: 'Enter your authenticator code' })).toBeVisible()
    await expect(code).toBeFocused()
    await code.fill('012345')
    await code.press('Enter')

    await expect(page).toHaveURL('/security')
    await expect(page.getByRole('heading', { level: 1, name: 'Sign-in security' })).toBeVisible()

    const login = requests.find((request) => request.path === '/api/auth/login')!
    expect(login.body).toEqual({ password: ownerPassword })
    expect(login.headers.origin).toBe(new URL(baseURL!).origin)
    expect(requests.find((request) => request.path === '/api/auth/login/totp')!.body).toEqual({
      code: '012345',
    })
    for (const request of requests) {
      expect(request.headers.referer).toBeUndefined()
    }
  })

  test('shows a rejected password without leaving the page', async ({ page }) => {
    await mockAuthApi(page, {
      'GET /api/auth/session': { status: 401 },
      'POST /api/auth/login': { status: 401 },
    })

    await page.goto('/login')
    await page.getByLabel('Password', { exact: true }).fill('wrong fixture password')
    await page.getByRole('button', { name: 'Sign in', exact: true }).click()

    await expect(page.getByRole('alert')).toHaveText('That password didn’t work.')
    await expect(page).toHaveURL('/login')
  })

  test('signs in with a passkey through a real WebAuthn ceremony', async ({ page, baseURL }) => {
    const authenticator = await addVirtualAuthenticator(page)
    const passkey = await authenticator.addPasskey('localhost')
    const challenge = 'c3ludGhldGljLWUyZS1jaGFsbGVuZ2U'
    const requests = await mockAuthApi(page, {
      'GET /api/auth/session': { status: 401 },
      'POST /api/auth/passkey/assert/options': {
        status: 200,
        json: {
          challenge,
          timeout: 60000,
          rpId: 'localhost',
          allowCredentials: [],
          userVerification: 'required',
          hints: [],
        },
      },
      'POST /api/auth/passkey/assert/verify': { status: 204 },
    })

    await mockLibraryApi(page)

    await page.goto('/login')
    await page.getByRole('button', { name: 'Sign in with a passkey' }).click()

    await expect(page).toHaveURL('/')
    await expect(page.getByRole('heading', { level: 1, name: 'Library' })).toBeVisible()
    const verify = requests.find((request) => request.path === '/api/auth/passkey/assert/verify')!
    const assertion = verify.body as {
      id: string
      response: { clientDataJSON: string; userHandle: string; signature: string }
    }
    expect(assertion.id).toBe(passkey.id)
    expect(assertion.response.userHandle).toBe(passkey.userHandle)
    expect(assertion.response.signature).toBeTruthy()
    expect(readClientData(assertion.response.clientDataJSON)).toMatchObject({
      type: 'webauthn.get',
      origin: new URL(baseURL!).origin,
      challenge,
    })
    expect(requests.some((request) => request.path === '/api/auth/login')).toBe(false)
  })

  test('registers a passkey from the security screen', async ({ page }) => {
    const authenticator = await addVirtualAuthenticator(page)
    const requests = await mockAuthApi(page, {
      'GET /api/auth/session': { status: 204 },
      'POST /api/auth/passkey/register/options': {
        status: 200,
        json: {
          rp: { id: 'localhost', name: 'Violet Evergarden' },
          user: { name: 'owner', id: 'ul0TGX6Lu0OnjDx3_lfNQA', displayName: 'Violet Owner' },
          challenge: '8JOBFTY-nc6Km8hRn3St9g',
          pubKeyCredParams: [
            { type: 'public-key', alg: -7 },
            { type: 'public-key', alg: -257 },
          ],
          timeout: 60000,
          attestation: 'none',
          attestationFormats: [],
          authenticatorSelection: {
            residentKey: 'required',
            requireResidentKey: true,
            userVerification: 'required',
          },
          hints: [],
          excludeCredentials: [],
        },
      },
      'POST /api/auth/passkey/register/verify': { status: 204 },
    })

    await page.goto('/security')
    await page.getByLabel('Current password').nth(1).fill(ownerPassword)
    await page.getByRole('button', { name: 'Add a passkey' }).click()

    await expect(page.getByRole('status').filter({ hasText: 'Passkey added.' })).toBeVisible()
    const verify = requests.find((request) => request.path.endsWith('/register/verify'))!
    const registration = verify.body as { id: string; response: { clientDataJSON: string } }
    expect(await authenticator.credentialIds()).toEqual([registration.id])
    expect(readClientData(registration.response.clientDataJSON).type).toBe('webauthn.create')
  })
})

test('runs first-run setup from the sign-in link', async ({ page }) => {
  const setupToken = 'a1'.repeat(32)
  const requests = await mockAuthApi(page, {
    'GET /api/auth/session': { status: 401 },
    'POST /api/auth/setup': { status: 204 },
  })

  await page.goto('/login')
  await page.getByRole('link', { name: 'Run first-time setup' }).click()
  await expect(page).toHaveURL('/setup')
  await expect(page.getByRole('heading', { level: 1, name: 'Set up Violet' })).toBeFocused()

  await page.getByLabel('Setup token', { exact: true }).fill(setupToken)
  await page.getByLabel('Owner password', { exact: true }).fill(ownerPassword)
  await page.getByRole('button', { name: 'Create owner account' }).click()

  await expect(page).toHaveURL('/security')
  const setup = requests.find((request) => request.path === '/api/auth/setup')!
  expect(setup.headers['x-violet-setup-token']).toBe(setupToken)
  expect(setup.body).toEqual({ password: ownerPassword })
  expect(setup.url).not.toContain(setupToken)
})
