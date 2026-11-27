/// <reference lib="dom" />
// Page callbacks below run in the browser, so they use DOM types.
import { createHmac } from 'node:crypto'
import type { APIRequestContext, Page } from '@playwright/test'
import type { StackState } from './stackState.ts'
import { anonymousApi, eventually, expect, readItem, test } from './stackTest.ts'

/**
 * Public pages the server fetches for bare URL saves. Violet only fetches public destinations,
 * so these tests need outbound internet access from the app and renderer containers. Both
 * pages are reserved examples (RFC 2606) with stable content.
 */
const htmlOnlyPage = 'https://example.com/'
const screenshotPage = 'https://example.org/'
const pageTitle = 'Example Domain'
/** Text both pages show in their body. The pages have no heading element. */
const pageText = /documentation examples/

/** Sets both capture settings through the Settings screen and waits for the saved notice. */
async function saveCaptureSettings(page: Page, visualSnapshots: boolean) {
  await page.goto('/settings')
  const screenshots = page.getByRole('switch', {
    name: 'Save a full-page screenshot with Vault pages',
  })
  await expect(page.getByLabel('Keep Stream captures for (days)')).toHaveValue(/\d+/)
  if ((await screenshots.isChecked()) !== visualSnapshots) {
    await screenshots.click()
  }
  await page.getByRole('button', { name: 'Save Capture Settings' }).click()
  await expect(page.getByText('Capture settings saved.')).toBeVisible()
}

/** Saves a page address from the Direct Save screen and opens the saved item. */
async function savePageFromWorkspace(page: Page, url: string): Promise<string> {
  await page.goto('/save')
  await page.getByLabel('Page address').fill(url)
  await page.getByRole('button', { name: 'Save Page' }).click()
  const opened = page
    .getByRole('region', { name: 'Save a webpage' })
    .getByRole('link', { name: 'Open the saved item' })
  // The server fetches and archives the page, which can take several seconds.
  await expect(opened).toBeVisible({ timeout: 60_000 })
  await opened.click()
  await expect(page).toHaveURL(/\/items\/[0-9a-f-]{36}$/)
  return page.url().split('/').at(-1)!
}

/** Builds a snapshot link with the deployment's key, the way the server signs one. */
function forgeSnapshotLink(stack: StackState, kind: string, id: string, exp: number): string {
  const sig = createHmac('sha256', Buffer.from(stack.signingKey, 'hex'))
    .update(`${kind}:${id}:${exp}`, 'ascii')
    .digest('hex')
  return `/api/snapshots/${id}/raw?exp=${exp}&sig=${sig}`
}

/** Issues a fresh signed snapshot link for an item through the owner API. */
async function issueSnapshotLink(api: APIRequestContext, id: string): Promise<string> {
  const response = await api.post(`/api/auth/signed-links/snapshot/${id}`)
  expect(response.status()).toBe(200)
  return ((await response.json()) as { url: string }).url
}

test.describe('explicit Vault webpage saves', () => {
  test('a default save keeps reader text and an HTML archive shown in an empty sandbox', async ({
    page,
    ownerApi,
    playwright,
    stack,
  }) => {
    await saveCaptureSettings(page, false)
    const id = await savePageFromWorkspace(page, htmlOnlyPage)

    const item = await readItem(ownerApi, id)
    expect(item).toMatchObject({
      tier: 'Vault',
      expiresAt: null,
      hasHtmlSnapshot: true,
      hasVisualSnapshot: false,
    })
    expect(item!.readableMarkdown).toContain('domain')

    await expect(page.getByRole('heading', { level: 1, name: pageTitle })).toBeVisible()
    await expect(page.getByRole('tab', { name: 'Screenshot' })).toHaveCount(0)
    await page.getByRole('tab', { name: 'Snapshot' }).click()
    const frame = page.locator(`iframe[title="Archived snapshot of ${pageTitle}"]`)
    await expect(frame).toHaveAttribute('sandbox', '')
    await expect(frame).toHaveAttribute(
      'src',
      /^\/api\/snapshots\/[0-9a-f-]{36}\/raw\?exp=\d+&sig=[0-9a-f]{64}$/,
    )
    // The archived page renders inside the opaque-origin frame.
    await expect(
      page.frameLocator('iframe[title^="Archived snapshot"]').locator('body'),
    ).toContainText(pageText)

    // The raw route serves the archive only with a valid signature, and with a sandbox CSP.
    const anonymous = await anonymousApi(playwright, stack)
    const signed = await issueSnapshotLink(ownerApi, id)
    const raw = await anonymous.get(signed)
    expect(raw.status()).toBe(200)
    expect(raw.headers()['content-type']).toContain('text/html')
    expect(raw.headers()['content-security-policy']).toMatch(/(^|;)\s*sandbox/)
    expect(raw.headers()['content-security-policy']).toContain("default-src 'none'")
    expect(await raw.text()).toContain(pageTitle)

    const tampered = signed.replace(
      /sig=([0-9a-f])/,
      (_, first: string) => `sig=${first === '0' ? '1' : '0'}`,
    )
    expect((await anonymous.get(tampered)).status()).toBe(401)
    const expired = forgeSnapshotLink(stack, 'snapshot', id, Math.floor(Date.now() / 1000) - 60)
    expect((await anonymous.get(expired)).status()).toBe(401)
    // Control: the same forging produces an accepted link while unexpired.
    const live = forgeSnapshotLink(stack, 'snapshot', id, Math.floor(Date.now() / 1000) + 60)
    expect((await anonymous.get(live)).status()).toBe(200)
    // A signature for another resource kind, or moved to another item, does not transfer.
    const mediaSignature = forgeSnapshotLink(stack, 'media', id, Math.floor(Date.now() / 1000) + 60)
    expect((await anonymous.get(mediaSignature)).status()).toBe(401)
    const otherId = '00000000-0000-4000-8000-000000000000'
    expect((await anonymous.get(signed.replace(id, otherId))).status()).toBe(401)
    await anonymous.dispose()
  })

  test('with visual snapshots on, a save also keeps a full-page screenshot', async ({
    page,
    ownerApi,
  }) => {
    await saveCaptureSettings(page, true)
    try {
      const id = await savePageFromWorkspace(page, screenshotPage)
      const item = await eventually(
        () => readItem(ownerApi, id),
        (current) => current?.hasVisualSnapshot === true,
      )
      expect(item).toMatchObject({ tier: 'Vault', hasHtmlSnapshot: true, hasVisualSnapshot: true })

      await page.getByRole('tab', { name: 'Screenshot' }).click()
      const screenshot = page.getByRole('img', { name: `Full-page screenshot of ${pageTitle}` })
      await expect(screenshot).toBeVisible()
      await expect
        .poll(() => screenshot.evaluate((image: HTMLImageElement) => image.naturalWidth))
        .toBeGreaterThan(100)
      await page.getByRole('tab', { name: 'Snapshot' }).click()
      await expect(
        page.frameLocator('iframe[title^="Archived snapshot"]').locator('body'),
      ).toContainText(pageText)
    } finally {
      await saveCaptureSettings(page, false)
    }
  })
})
