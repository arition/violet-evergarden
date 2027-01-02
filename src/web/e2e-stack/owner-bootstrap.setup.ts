import { anonymousApi, expect, test } from './stackTest.ts'

/**
 * Creates the single owner through the first-run setup screen and stores the signed-in browser
 * state for every later stack test. Covers owner-auth "First-run owner setup succeeds" and
 * "Repeated setup attempt is rejected".
 */
test('first-run setup creates the owner once and signs them in', async ({
  page,
  playwright,
  stack,
}) => {
  // Before setup nothing in the library is readable.
  const anonymous = await anonymousApi(playwright, stack)
  expect((await anonymous.get('/api/library/items')).status()).toBe(401)

  await page.goto('/login')
  await page.getByRole('link', { name: 'Run first-time setup' }).click()
  await expect(page).toHaveURL('/setup')
  await page.getByLabel('Setup token', { exact: true }).fill(stack.setupToken)
  await page.getByLabel('Owner password', { exact: true }).fill(stack.ownerPassword)
  await page.getByRole('button', { name: 'Create owner account' }).click()

  // Setup signs the owner in: the protected security screen opens without a login step.
  await expect(page).toHaveURL('/security')
  await expect(page.getByRole('heading', { level: 1, name: 'Sign-in security' })).toBeVisible()
  const session = (await page.context().cookies()).find(
    (cookie) => cookie.name === '__Host-violet_session',
  )
  expect(session).toMatchObject({ httpOnly: true, secure: true, sameSite: 'Lax' })
  expect((await page.request.get('/api/auth/session')).status()).toBe(204)
  await page.context().storageState({ path: stack.ownerStorageStatePath })

  // The endpoint is now closed, even with the correct token, and the password is unchanged.
  const repeated = await anonymous.post('/api/auth/setup', {
    headers: { 'X-Violet-Setup-Token': stack.setupToken, Origin: stack.origin },
    data: { password: 'a different password that must not be stored' },
  })
  expect(repeated.status()).toBe(403)
  const rejectedLogin = await anonymous.post('/api/auth/login', {
    headers: { Origin: stack.origin },
    data: { password: 'a different password that must not be stored' },
  })
  expect(rejectedLogin.status()).toBe(401)
  const login = await anonymous.post('/api/auth/login', {
    headers: { Origin: stack.origin },
    data: { password: stack.ownerPassword },
  })
  expect(login.status()).toBe(204)
  await anonymous.dispose()
})

/**
 * Configures the stand-in vision and embedding providers (`http://fakes:8081/v1`) from Settings
 * in default owner mode so later stack tests can exercise AI tags, semantic search, and
 * embedding model re-indexing.
 */
test('the owner chooses the AI providers in Settings', async ({ browser, stack }) => {
  const context = await browser.newContext({
    baseURL: stack.origin,
    storageState: stack.ownerStorageStatePath,
  })
  try {
    const page = await context.newPage()
    await page.goto('/settings')
    const form = page.getByRole('form', { name: 'AI enrichment' })
    const embeddingsGroup = form.getByRole('group', { name: 'Text embeddings' })
    for (const [group, label, model] of [
      [form.getByRole('group', { name: 'Image descriptions' }), 'image descriptions', 'e2e-vision'],
      [embeddingsGroup, 'text embeddings', 'e2e-embeddings'],
    ] as const) {
      await group.getByRole('switch', { name: `Use a provider for ${label}` }).click()
      await group.getByLabel('Endpoint').fill('http://fakes:8081/v1')
      await group.getByLabel('Model name').fill(model)
    }
    await embeddingsGroup.getByLabel('Dimensions', { exact: true }).fill('64')
    await expect(
      embeddingsGroup.getByRole('switch', { name: 'Use this provider for search queries' }),
    ).toBeChecked()
    await form.getByRole('button', { name: 'Save AI Providers' }).click()
    await expect(form.getByRole('status')).toHaveText('AI provider settings saved.')

    const saved = await page.request.get('/api/auth/deep-enrichment/settings')
    expect(saved.status()).toBe(200)
    expect(await saved.json()).toMatchObject({
      management: 'Owner',
      vision: { baseUrl: 'http://fakes:8081/v1/', model: 'e2e-vision' },
      embeddings: { baseUrl: 'http://fakes:8081/v1/', model: 'e2e-embeddings', dimensions: 64 },
      sendsSearchQueries: true,
    })
  } finally {
    await context.close()
  }
})
