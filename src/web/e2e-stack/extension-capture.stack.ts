import type { APIRequestContext, Request } from '@playwright/test'
import { launchExtension, pairExtension, storedDeviceToken } from './extensionHarness.ts'
import type { ExtensionBrowser } from './extensionHarness.ts'
import { FixtureSite } from './fixtureSite.ts'
import { visionTags } from './stack/fakeServices.ts'
import {
  bearerApi,
  createOwnerApi,
  eventually,
  expect,
  issueDevice,
  listItems,
  readItem,
  searchText,
  sha256Hex,
  test,
  uniqueSuffix,
} from './stackTest.ts'
import type { LibraryItem } from './stackTest.ts'

/** Host names of the fixture site. None of them matches a built-in passive capture exclusion. */
const hosts = {
  open: 'harbor-notes.test',
  pagesOnly: 'gallery-pages.test',
  blocked: 'quiet-corner.test',
  /** Starts with `accounts`, which the built-in sign-in heuristic always skips. */
  signIn: 'accounts.harbor-notes.test',
}
/** Dwell plus delivery: 10 seconds of reading, then the outbox sends the capture. */
const captureTimeoutMs = 45_000

/** The capture the extension's background sent to an ingest route, as the server received it. */
interface SentCapture {
  path: string
  body: Record<string, unknown>
}

test.describe.serial('browser extension against the running stack', () => {
  const run = uniqueSuffix()
  // A per-run seed keeps the lamp image new to the server, so its first upload carries bytes.
  const lampSeed = Number.parseInt(run, 16)
  const site = new FixtureSite()
  const deviceName = `Chromium e2e ${run}`
  let port = 0
  let browser: ExtensionBrowser
  let owner: APIRequestContext
  const sent: SentCapture[] = []
  let streamImage: LibraryItem
  let streamPage: LibraryItem

  /** Address of a fixture page under one of the mapped host names. */
  const pageUrl = (host: string, path: string) => `http://${host}:${port}${path}`

  test.beforeAll(async ({ playwright, stack }) => {
    site.addPage(
      { path: `/log/${run}`, title: `Lighthouse log ${run}`, imagePath: '/media/lamp.png' },
      40,
      lampSeed,
    )
    site.addPage(
      {
        path: `/log/${run}-revisited`,
        title: `Lighthouse log revisited ${run}`,
        imagePath: '/media/lamp.png',
      },
      40,
      lampSeed,
    )
    site.addPage(
      { path: `/bounce/${run}`, title: `Quick bounce ${run}`, imagePath: '/media/bounce.png' },
      90,
    )
    site.addPage(
      { path: `/gallery/${run}`, title: `Gallery wall ${run}`, imagePath: '/media/wall.png' },
      140,
    )
    site.addPage(
      { path: `/quiet/${run}`, title: `Quiet corner ${run}`, imagePath: '/media/quiet.png' },
      200,
    )
    site.addPage(
      {
        path: `/account/${run}`,
        title: `Account overview ${run}`,
        imagePath: '/media/account.png',
      },
      220,
    )
    site.addPage(
      { path: `/offline/${run}-first`, title: `Offline first ${run}`, imagePath: '/media/o1.png' },
      10,
    )
    site.addPage(
      {
        path: `/offline/${run}-second`,
        title: `Offline second ${run}`,
        imagePath: '/media/o2.png',
      },
      30,
    )
    port = await site.start()

    browser = await launchExtension(stack, { mappedHosts: Object.values(hosts) })
    owner = await createOwnerApi(playwright, stack)
    // Records what the background posts to the capture routes, including from its service worker.
    browser.context.on('request', (request: Request) => {
      const url = new URL(request.url())
      if (
        url.origin === stack.origin &&
        url.pathname.startsWith('/api/ingest/') &&
        request.method() === 'POST'
      ) {
        sent.push({ path: url.pathname, body: request.postDataJSON() as Record<string, unknown> })
      }
    })
  })

  test.afterAll(async () => {
    await browser?.close()
    await owner?.dispose()
    await site.stop()
  })

  /** Shows a page as the active tab of the focused window for `ms` milliseconds. */
  async function read(path: string, host: string, ms: number) {
    const tab = await browser.context.newPage()
    await tab.goto(pageUrl(host, path))
    await tab.bringToFront()
    await tab.waitForTimeout(ms)
    return tab
  }

  /** The device's bearer token, read from the extension's own storage. */
  const storedToken = () => storedDeviceToken(browser)

  test('pairs through the owner approval page and keeps its token in extension storage', async ({
    stack,
  }) => {
    const settings = await pairExtension(browser, stack, deviceName)
    const token = await storedToken()
    expect(token).toMatch(/^ve_pat_/)
    const devices = (await (await owner.get('/api/auth/devices')).json()) as {
      name: string
      revokedAt: string | null
    }[]
    expect(devices).toContainEqual(expect.objectContaining({ name: deviceName, revokedAt: null }))

    // The harness granted website access at install, which stands in for the owner clicking
    // Allow in Chrome's prompt, so passive capture is already able to run.
    await expect(settings.getByRole('button', { name: 'Remove website access' })).toBeVisible()

    // Rules for the two restricted fixture hosts.
    for (const [domain, rule] of [
      [hosts.pagesOnly, 'Pages Only: pages, no images'],
      [hosts.blocked, 'Block Domain: nothing'],
    ] as const) {
      await settings.getByLabel('Domain', { exact: true }).fill(domain)
      await settings.getByLabel('Rule', { exact: true }).selectOption({ label: rule })
      await settings.getByRole('button', { name: 'Add rule' }).click()
      await expect(settings.getByLabel(`Rule for ${domain}`)).toBeVisible()
    }
    await settings.close()
  })

  test('captures a page read for ten seconds and its large image into Stream', async () => {
    const tab = await read(`/log/${run}`, hosts.open, 12_000)
    const items = await eventually(
      () => listItems(owner, { tier: 'Stream' }),
      (current) =>
        current.some((item) => item.title === `Lighthouse log ${run}`) &&
        current.some(
          (item) =>
            item.kind === 'Image' && item.canonicalUrl === pageUrl(hosts.open, '/media/lamp.png'),
        ),
      { timeoutMs: captureTimeoutMs, message: 'The passive page and image never reached Stream.' },
    )
    await tab.close()
    streamPage = items.find((item) => item.title === `Lighthouse log ${run}`)!
    streamImage = items.find(
      (item) => item.canonicalUrl === pageUrl(hosts.open, '/media/lamp.png'),
    )!
    expect(streamPage).toMatchObject({
      kind: 'Webpage',
      tier: 'Stream',
      canonicalUrl: pageUrl(hosts.open, `/log/${run}`),
    })
    expect(streamPage.expiresAt).not.toBeNull()
    const detail = await readItem(owner, streamPage.id)
    expect(detail!.readableMarkdown).toContain('The keeper climbed the spiral stair')
    expect(detail).toMatchObject({ hasHtmlSnapshot: false, hasVisualSnapshot: false })

    // The image bytes were read in the browser and uploaded once, linked to the page.
    const lampBytes = site.images.get('/media/lamp.png')!
    const imageUploads = sent.filter((capture) => capture.path === '/api/ingest/image')
    expect(imageUploads).toHaveLength(1)
    expect(imageUploads[0]!.body).toMatchObject({
      tier: 'Stream',
      sha256: sha256Hex(lampBytes),
      sourcePageUrl: pageUrl(hosts.open, `/log/${run}`),
    })
    expect(Buffer.from(String(imageUploads[0]!.body.bytes), 'base64').equals(lampBytes)).toBe(true)
    // The site refuses the same image without the page's cookie and Referer, so only a read
    // inside the browser could have produced these bytes.
    expect((await fetch(`http://127.0.0.1:${port}/media/lamp.png`)).status).toBe(403)
  })

  test('skips re-uploading an image the server already stores', async ({ playwright, stack }) => {
    const lampBytes = site.images.get('/media/lamp.png')!
    const tab = await read(`/log/${run}-revisited`, hosts.open, 12_000)
    await eventually(
      () => listItems(owner, { tier: 'Stream' }),
      (current) => current.some((item) => item.title === `Lighthouse log revisited ${run}`),
      { timeoutMs: captureTimeoutMs, message: 'The second page never reached Stream.' },
    )
    await eventually(
      async () => sent.filter((capture) => capture.path === '/api/ingest/image').length,
      (count) => count >= 2,
      { timeoutMs: captureTimeoutMs, message: 'The image on the second page was never sent.' },
    )
    await tab.close()
    // Preflight found the digest, so the second capture carries the hash without the bytes.
    const second = sent.filter((capture) => capture.path === '/api/ingest/image')[1]!
    expect(second.body).toMatchObject({
      sha256: sha256Hex(lampBytes),
      sourcePageUrl: pageUrl(hosts.open, `/log/${run}-revisited`),
    })
    expect(second.body.bytes ?? null).toBeNull()
    expect(sent.some((capture) => capture.path === '/api/ingest/preflight')).toBe(true)

    // The same contract with the extension's own token: the server reports the blob present.
    const device = await bearerApi(playwright, stack, (await storedToken())!)
    const preflight = await device.post('/api/ingest/preflight', {
      data: {
        sha256Hashes: [sha256Hex(lampBytes)],
        canonicalUrls: [pageUrl(hosts.open, `/log/${run}`)],
      },
    })
    expect(preflight.status()).toBe(200)
    expect(await preflight.json()).toMatchObject({
      images: [{ sha256: sha256Hex(lampBytes), present: true }],
      urls: [{ canonicalUrl: pageUrl(hosts.open, `/log/${run}`), present: true }],
    })
    await device.dispose()
  })

  test('honors Pages Only and Block Domain rules and drops a quick bounce', async () => {
    const before = sent.length
    const bounce = await read(`/bounce/${run}`, hosts.open, 3_000)
    await bounce.close()
    const pagesOnly = await read(`/gallery/${run}`, hosts.pagesOnly, 12_000)
    const blocked = await read(`/quiet/${run}`, hosts.blocked, 12_000)
    const signIn = await read(`/account/${run}`, hosts.signIn, 12_000)
    await eventually(
      () => listItems(owner, { tier: 'Stream' }),
      (current) => current.some((item) => item.title === `Gallery wall ${run}`),
      { timeoutMs: captureTimeoutMs, message: 'The Pages Only page was never captured.' },
    )
    // Give any wrongly queued capture time to arrive before checking it did not.
    await blocked.waitForTimeout(5_000)
    await pagesOnly.close()
    await blocked.close()
    await signIn.close()

    const items = await listItems(owner)
    expect(items).not.toContainEqual(
      expect.objectContaining({ kind: 'Webpage', title: `Quick bounce ${run}` }),
    )
    expect(items.map((item) => item.title)).not.toContain(`Quiet corner ${run}`)
    expect(items.map((item) => item.title)).not.toContain(`Account overview ${run}`)
    const later = sent.slice(before)
    const pages = later.filter((capture) => capture.path === '/api/ingest/webpage')
    expect(pages.map((capture) => capture.body.url)).toEqual([
      pageUrl(hosts.pagesOnly, `/gallery/${run}`),
    ])
    // The image sweep does not wait for page dwell, so the bounce's large image may have been
    // saved. Neither restricted host sent an image.
    const imageSources = later
      .filter((capture) => capture.path === '/api/ingest/image')
      .map((capture) => capture.body.sourcePageUrl)
    expect(
      imageSources.filter((source) => source !== pageUrl(hosts.open, `/bounce/${run}`)),
    ).toEqual([])
  })

  test('keeps passive captures in the outbox while the server is unreachable and sends them in order', async ({
    stack,
  }) => {
    test.setTimeout(240_000)
    // Every capture request fails as if the server were down, including the background's.
    const unreachable = `${stack.origin}/api/ingest/**`
    await browser.context.route(unreachable, (route) => route.abort('connectionrefused'))
    const first = await read(`/offline/${run}-first`, hosts.pagesOnly, 12_000)
    await first.close()
    const second = await read(`/offline/${run}-second`, hosts.pagesOnly, 12_000)
    await second.close()
    const titles = (await listItems(owner)).map((item) => item.title)
    expect(titles).not.toContain(`Offline first ${run}`)
    expect(titles).not.toContain(`Offline second ${run}`)

    // The server is back. The outbox retries on its own, at the earliest 30 seconds after the
    // failure, and sends the older capture first.
    await browser.context.unroute(unreachable)
    const items = await eventually(
      () => listItems(owner, { tier: 'Stream' }),
      (current) =>
        current.some((item) => item.title === `Offline first ${run}`) &&
        current.some((item) => item.title === `Offline second ${run}`),
      { timeoutMs: 150_000, intervalMs: 2_000, message: 'The queued captures were never sent.' },
    )
    const newestFirst = items.map((item) => item.title)
    expect(newestFirst.indexOf(`Offline second ${run}`)).toBeLessThan(
      newestFirst.indexOf(`Offline first ${run}`),
    )
  })

  test('Save to Vault in the popup archives a page on a blocked domain', async () => {
    const article = await browser.context.newPage()
    await article.goto(pageUrl(hosts.blocked, `/quiet/${run}`))
    await article.bringToFront()
    // Playwright cannot click the toolbar button, so the background opens the popup page in a
    // background tab. The article stays the active tab, which is what the popup saves.
    const popupOpened = browser.context.waitForEvent('page', (page) =>
      page.url().endsWith('/popup.html'),
    )
    await browser.background.evaluate(async () => {
      const { chrome } = globalThis as unknown as {
        chrome: {
          runtime: { getURL(path: string): string }
          tabs: { create(options: { url: string; active: boolean }): Promise<unknown> }
        }
      }
      await chrome.tabs.create({ url: chrome.runtime.getURL('popup.html'), active: false })
    })
    const popup = await popupOpened
    await expect(popup.getByText(`Quiet corner ${run}`)).toBeVisible()
    await popup.getByLabel('Tags').fill(`popup${run}`)
    await popup.getByRole('button', { name: 'Save to Vault' }).click()
    await expect(
      popup
        .getByRole('status')
        .filter({ hasText: 'It goes to Vault as soon as the server answers.' }),
    ).toBeVisible()
    await popup.close()

    const saved = await eventually(
      () => listItems(owner, { tier: 'Vault' }),
      (current) => current.some((item) => item.title === `Quiet corner ${run}`),
      { timeoutMs: captureTimeoutMs, message: 'The popup save never reached Vault.' },
    )
    const item = await readItem(
      owner,
      saved.find((entry) => entry.title === `Quiet corner ${run}`)!.id,
    )
    expect(item).toMatchObject({
      kind: 'Webpage',
      tier: 'Vault',
      expiresAt: null,
      canonicalUrl: pageUrl(hosts.blocked, `/quiet/${run}`),
      hasHtmlSnapshot: true,
    })
    expect(item!.tags).toContainEqual(
      expect.objectContaining({ name: `popup${run}`, source: 'manual' }),
    )
    expect(item!.readableMarkdown).toContain('The keeper climbed the spiral stair')
    // The archive is the page as the browser rendered it, served through a signed link.
    const link = await owner.post(`/api/auth/signed-links/snapshot/${item!.id}`)
    expect(link.status()).toBe(200)
    const snapshot = await owner.get(((await link.json()) as { url: string }).url)
    expect(snapshot.status()).toBe(200)
    expect(await snapshot.text()).toContain(`Quiet corner ${run}`)
    await article.close()
  })

  test('promotes Stream captures in the workspace and accepts an AI tag', async ({
    playwright,
    stack,
  }) => {
    const providerCalls = async () => {
      const control = await playwright.request.newContext({ baseURL: stack.controlUrl })
      const calls = (await (await control.get('/provider/calls')).json()) as {
        vision: number
        embeddings: number
      }
      await control.dispose()
      return calls
    }
    const callsBefore = await providerCalls()
    const workspace = await browser.context.newPage()
    await workspace.goto(`${stack.origin}/items/${streamImage.id}`)
    const main = workspace.getByRole('main')
    await expect(main.getByText('Expires')).toBeVisible()
    await main.getByRole('button', { name: 'Promote to Vault' }).click()
    await expect(main.getByText('Moved to Vault.')).toBeVisible()
    await expect(main.getByText('Expires')).toHaveCount(0)

    // Promotion queues the deep pass, whose vision provider suggests tags with AI provenance.
    const enriched = await eventually(
      () => readItem(owner, streamImage.id),
      (item) => item!.tags.some((tag) => tag.source === 'ai'),
      { timeoutMs: 90_000, message: 'The promoted image never received AI tags.' },
    )
    expect(enriched).toMatchObject({ tier: 'Vault', expiresAt: null })
    expect(
      enriched!.tags
        .filter((tag) => tag.source === 'ai')
        .map((tag) => tag.name)
        .sort(),
    ).toEqual([...visionTags].sort())
    expect(enriched!.tags.filter((tag) => tag.source === 'manual')).toEqual([])
    const callsAfter = await eventually(
      providerCalls,
      (calls) => calls.embeddings > callsBefore.embeddings,
    )
    expect(callsAfter.vision).toBeGreaterThan(callsBefore.vision)
    // The description is searchable by keyword.
    expect((await searchText(owner, 'vellum lantern', 'keyword')).map((hit) => hit.id)).toContain(
      streamImage.id,
    )

    await workspace.reload()
    const suggested = main.getByRole('list', { name: 'Suggested by AI' })
    const yours = main.getByRole('list', { name: 'Your tags' })
    await expect(suggested.getByRole('listitem')).toHaveCount(2)
    await suggested.getByRole('button', { name: `Accept AI tag ${visionTags[1]}` }).click()
    await expect(yours.getByRole('listitem')).toHaveText([visionTags[1]!])
    await expect(suggested.getByRole('listitem')).toHaveText([new RegExp(visionTags[0]!)])
    const accepted = await readItem(owner, streamImage.id)
    expect(
      accepted!.tags
        .map(({ name, source }) => ({ name, source }))
        .sort((a, b) => a.name.localeCompare(b.name)),
    ).toEqual([
      { name: visionTags[0], source: 'ai' },
      { name: visionTags[1], source: 'manual' },
    ])

    // The page promotes the same way and keeps its ID.
    await workspace.goto(`${stack.origin}/items/${streamPage.id}`)
    await main.getByRole('button', { name: 'Promote to Vault' }).click()
    await expect(main.getByText('Moved to Vault.')).toBeVisible()
    expect(await readItem(owner, streamPage.id)).toMatchObject({ tier: 'Vault', expiresAt: null })
    await workspace.close()
  })

  test('revoking the device in Settings blocks only its token', async ({ playwright, stack }) => {
    const token = await storedToken()
    const other = await issueDevice(owner, playwright, stack, `Other device ${run}`)
    const settings = await browser.context.newPage()
    await settings.goto(`${stack.origin}/settings`)
    await settings.getByRole('button', { name: `Revoke ${deviceName}` }).click()
    await settings
      .getByRole('alertdialog', { name: `Revoke ${deviceName}?` })
      .getByRole('button', { name: 'Revoke Device' })
      .click()
    await expect(
      settings.getByText(`${deviceName} was revoked. It can no longer save captures.`),
    ).toBeVisible()

    const revoked = await bearerApi(playwright, stack, token!)
    expect((await revoked.post('/api/ingest/preflight', { data: {} })).status()).toBe(401)
    expect((await other.api.post('/api/ingest/preflight', { data: {} })).status()).toBe(200)
    expect((await owner.get('/api/auth/session')).status()).toBe(204)
    await revoked.dispose()
    await other.api.dispose()
  })
})
