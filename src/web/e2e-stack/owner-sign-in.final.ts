import type { BrowserContext, Page } from '@playwright/test'
import { addVirtualAuthenticator } from '../e2e/virtualAuthenticator.ts'
import { anonymousApi, expect, test } from './stackTest.ts'
import { nextTotpCode, totpCode } from './totp.ts'

/** Name of the owner's session cookie. */
const sessionCookie = '__Host-violet_session'

/**
 * Real sign-in ceremonies against the stack: sign-out, TOTP, passkeys and throttling. These change
 * how the owner signs in and end the shared session, so the `final` project runs them after every
 * other stack test. They share one browser page, which holds the virtual authenticator.
 */
test.describe.serial('owner sign-in against the running stack', () => {
  let context: BrowserContext
  let page: Page
  let authenticator: Awaited<ReturnType<typeof addVirtualAuthenticator>>
  /** The TOTP secret enrolled by the TOTP test, needed again to add a passkey. */
  let totpSecret = ''

  test.beforeAll(async ({ browser, stack }) => {
    context = await browser.newContext({
      baseURL: stack.origin,
      storageState: stack.ownerStorageStatePath,
    })
    page = await context.newPage()
    authenticator = await addVirtualAuthenticator(page)
  })

  test.afterAll(async () => {
    await context?.close()
  })

  /** Signs out with the header button and waits for the sign-in screen. */
  async function signOut() {
    await page.getByRole('button', { name: 'Sign out' }).click()
    await expect(page).toHaveURL(/\/login/)
  }

  /**
   * Asks the server whether the browser's session is live. Sign-in lands on the library, which
   * loads several thumbnails at once, and the server answers owner requests beyond four in flight
   * with 429. So this asks again until the answer is something else.
   */
  async function liveSessionStatus(): Promise<number> {
    let status = 429
    await expect
      .poll(async () => {
        status = (await page.request.get('/api/auth/session')).status()
        return status
      })
      .not.toBe(429)
    return status
  }

  /** The current value of the session cookie in the shared context. */
  async function currentSession(): Promise<string | undefined> {
    return (await context.cookies()).find((cookie) => cookie.name === sessionCookie)?.value
  }

  test('signing out revokes the session cookie, which the server then rejects and clears', async ({
    playwright,
    stack,
  }) => {
    await page.goto('/security')
    await expect(page.getByRole('heading', { level: 1, name: 'Sign-in security' })).toBeVisible()
    const session = await currentSession()
    expect(session).toBeTruthy()

    await signOut()
    expect(await currentSession()).toBeUndefined()

    // A copy of the old cookie, replayed by another client, no longer authenticates.
    const replay = await anonymousApi(playwright, stack)
    const response = await replay.get('/api/library/items', {
      headers: { Cookie: `${sessionCookie}=${session}` },
    })
    expect(response.status()).toBe(401)
    const cleared = response
      .headersArray()
      .find(
        (header) =>
          header.name.toLowerCase() === 'set-cookie' &&
          header.value.startsWith(`${sessionCookie}=`),
      )
    expect(cleared?.value).toMatch(new RegExp(`^${sessionCookie}=;`))
    expect(cleared?.value).toMatch(/expires=Thu, 01 Jan 1970/i)
    await replay.dispose()

    // Protected screens send the owner back to sign in.
    await page.goto('/security')
    await expect(page).toHaveURL('/login?next=/security')
  })

  test('with TOTP on, a correct password alone does not sign in until a valid code follows', async ({
    stack,
  }) => {
    await page.getByLabel('Password', { exact: true }).fill(stack.ownerPassword)
    await page.getByRole('button', { name: 'Sign in', exact: true }).click()
    await expect(page).toHaveURL('/security')

    const totp = page.getByRole('region', { name: 'Authenticator app' })
    await totp.getByLabel('Current password').fill(stack.ownerPassword)
    await totp.getByRole('button', { name: 'Set up authenticator' }).click()
    const secret = (await totp.locator('code').first().textContent())!.trim()
    expect(secret).toMatch(/^[A-Z2-7]+$/)
    totpSecret = secret
    await totp.getByLabel('Code from your authenticator').fill(totpCode(secret, Date.now()))
    await totp.getByRole('button', { name: 'Turn on authenticator codes' }).click()
    await expect(
      totp.getByRole('status').filter({ hasText: 'Authenticator codes are on.' }),
    ).toBeVisible()

    await signOut()
    await page.getByLabel('Password', { exact: true }).fill(stack.ownerPassword)
    await page.getByRole('button', { name: 'Sign in', exact: true }).click()
    await expect(page.getByRole('heading', { name: 'Enter your authenticator code' })).toBeVisible()
    // The password step alone leaves the browser signed out.
    expect((await page.request.get('/api/auth/session')).status()).toBe(401)

    await page.getByLabel('Authenticator code').fill(await nextTotpCode(secret))
    await page.getByLabel('Authenticator code').press('Enter')
    await expect(page).toHaveURL('/')
    await expect(page.getByRole('heading', { level: 1, name: 'Library' })).toBeVisible()
    expect(await liveSessionStatus()).toBe(204)
  })

  test('a registered passkey signs in without a password or TOTP code', async ({ stack }) => {
    await page.goto('/security')
    const passkeys = page.getByRole('region', { name: 'Passkeys' })
    await passkeys.getByLabel('Current password').fill(stack.ownerPassword)
    // TOTP is on now, so adding a passkey also asks for a code.
    await passkeys.getByLabel('Authenticator code').fill(await nextTotpCode(totpSecret))
    await passkeys.getByRole('button', { name: 'Add a passkey' }).click()
    await expect(passkeys.getByRole('status').filter({ hasText: 'Passkey added.' })).toBeVisible()
    expect(await authenticator.credentialIds()).toHaveLength(1)

    await signOut()
    const passwordCalls: string[] = []
    page.on('request', (request) => {
      const path = new URL(request.url()).pathname
      if (path === '/api/auth/login' || path === '/api/auth/login/totp') {
        passwordCalls.push(path)
      }
    })
    await page.getByRole('button', { name: 'Sign in with a passkey' }).click()
    await expect(page).toHaveURL('/')
    await expect(page.getByRole('heading', { level: 1, name: 'Library' })).toBeVisible()
    expect(passwordCalls).toEqual([])
    expect(await liveSessionStatus()).toBe(204)
  })

  test('repeated failed sign-ins from one address are throttled with Retry-After', async ({
    playwright,
    stack,
  }) => {
    const client = await anonymousApi(playwright, stack)
    const login = (password: string) =>
      client.post('/api/auth/login', { headers: { Origin: stack.origin }, data: { password } })
    // The overlay allows 30 credential attempts per address per minute, counting earlier tests.
    let throttled = null
    for (let attempt = 0; attempt < 31 && throttled === null; attempt++) {
      const response = await login(`wrong password ${attempt}`)
      if (response.status() === 429) {
        throttled = response
      } else {
        expect(response.status()).toBe(401)
      }
    }
    expect(throttled, 'No attempt was throttled.').not.toBeNull()
    expect(Number(throttled!.headers()['retry-after'])).toBeGreaterThan(0)
    // While throttled, even the right password is refused, and the sign-in screen says so.
    expect((await login(stack.ownerPassword)).status()).toBe(429)
    await client.dispose()

    await signOut()
    await page.getByLabel('Password', { exact: true }).fill(stack.ownerPassword)
    await page.getByRole('button', { name: 'Sign in', exact: true }).click()
    await expect(page.getByRole('alert')).toHaveText(/^Too many attempts\./)
    await expect(page).toHaveURL(/\/login/)
  })
})
