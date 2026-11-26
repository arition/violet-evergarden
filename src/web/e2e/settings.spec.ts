import { expect, test } from '@playwright/test'
import type { Page, Route } from '@playwright/test'
import { mockAuthApi } from './authApiMock.ts'
import { mockLibraryApi, thumbnailPng } from './libraryApiMock.ts'

const savedId = '00000000-0000-4000-8000-0000000000aa'

/** A write the page sent, with the headers the backend checks. */
interface RecordedWrite {
  method: string
  path: string
  origin: string | undefined
  contentType: string | undefined
  body: Buffer | null
}

/** Synthetic paired devices; tokens never reach the browser. */
function syntheticDevices() {
  return [
    {
      id: 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa',
      name: 'Firefox on laptop',
      scopes: ['capture'],
      createdAt: '2026-03-01T12:00:00Z',
      revokedAt: null as string | null,
    },
    {
      id: 'bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb',
      name: 'Chromium on desktop',
      scopes: ['capture'],
      createdAt: '2026-02-01T12:00:00Z',
      revokedAt: null as string | null,
    },
  ]
}

/**
 * Serves the settings and direct save routes from in-memory state, the way the backend would,
 * and records every write. Each test gets its own state.
 */
async function mockSettingsBackend(page: Page) {
  await mockAuthApi(page, { 'GET /api/auth/session': { status: 204 } })
  let settings = { streamTtlDays: 30, visualSnapshotsEnabled: false }
  const devices = syntheticDevices()
  const writes: RecordedWrite[] = []
  const record = async (route: Route) => {
    const request = route.request()
    const headers = await request.allHeaders()
    writes.push({
      method: request.method(),
      path: new URL(request.url()).pathname,
      origin: headers.origin,
      contentType: headers['content-type'],
      body: request.postDataBuffer(),
    })
  }
  const json = (route: Route, status: number, body?: unknown) =>
    route.fulfill({
      status,
      headers: { 'Cache-Control': 'no-store' },
      contentType: body === undefined ? undefined : 'application/json',
      body: body === undefined ? undefined : JSON.stringify(body),
    })

  await page.route('**/api/settings', async (route) => {
    if (route.request().method() === 'PUT') {
      await record(route)
      settings = route.request().postDataJSON()
    }
    await json(route, 200, settings)
  })
  await page.route('**/api/auth/deep-enrichment/settings', (route) =>
    json(route, 200, {
      management: 'Deployment',
      status: 'Off',
      revision: null,
      lastRebuildAt: null,
      canStoreApiKeys: false,
      allowedBaseUrls: [],
      vision: null,
      embeddings: null,
      sendsSearchQueries: false,
    }),
  )
  await page.route('**/api/auth/devices', (route) => json(route, 200, devices))
  await page.route('**/api/auth/devices/*/revoke', async (route) => {
    await record(route)
    const id = new URL(route.request().url()).pathname.split('/').at(-2)
    const device = devices.find((candidate) => candidate.id === id && candidate.revokedAt === null)
    if (device === undefined) {
      await json(route, 404)
      return
    }
    device.revokedAt = '2026-03-02T09:00:00Z'
    await json(route, 204)
  })
  await page.route('**/api/library/save/*', async (route) => {
    await record(route)
    await json(route, 200, { id: savedId, tier: 'Vault', expiresAt: null })
  })
  return writes
}

test.describe('settings and direct save', () => {
  test('saved capture settings persist across a reload', async ({ page }) => {
    const writes = await mockSettingsBackend(page)

    await page.goto('/settings')
    await expect(page).toHaveTitle('Settings · Violet Evergarden')
    const days = page.getByLabel('Keep Stream captures for (days)')
    const screenshots = page.getByRole('switch', {
      name: 'Save a full-page screenshot with Vault pages',
    })
    await expect(days).toHaveValue('30')
    await expect(screenshots).not.toBeChecked()

    await days.fill('14')
    await screenshots.click()
    await page.getByRole('button', { name: 'Save Capture Settings' }).click()
    await expect(page.getByText('Capture settings saved.')).toBeVisible()

    const save = writes.find((write) => write.path === '/api/settings')!
    expect(save.origin).toBe(new URL(page.url()).origin)
    expect(JSON.parse(save.body!.toString())).toEqual({
      streamTtlDays: 14,
      visualSnapshotsEnabled: true,
    })

    await page.reload()
    await expect(days).toHaveValue('14')
    await expect(screenshots).toBeChecked()
  })

  test('revoking one paired device leaves the others active', async ({ page }) => {
    await page.emulateMedia({ reducedMotion: 'reduce' })
    const writes = await mockSettingsBackend(page)

    await page.goto('/settings')
    const devices = page.getByRole('list', { name: 'Paired devices' })
    await expect(devices.getByRole('listitem')).toHaveCount(2)

    await page.getByRole('button', { name: 'Revoke Firefox on laptop' }).click()
    const dialog = page.getByRole('alertdialog', { name: 'Revoke Firefox on laptop?' })
    await expect(dialog).toBeVisible()
    await page.keyboard.press('Escape')
    await expect(dialog).toBeHidden()
    expect(writes).toHaveLength(0)

    await page.getByRole('button', { name: 'Revoke Firefox on laptop' }).click()
    await dialog.getByRole('button', { name: 'Revoke Device' }).click()
    await expect(dialog).toBeHidden()

    const outcome = page.getByText('Firefox on laptop was revoked. It can no longer save captures.')
    await expect(outcome).toBeFocused()
    const laptop = devices.getByRole('listitem').filter({ hasText: 'Firefox on laptop' })
    await expect(laptop).toContainText('Revoked')
    await expect(laptop.getByRole('button')).toHaveCount(0)
    await expect(page.getByRole('button', { name: 'Revoke Chromium on desktop' })).toBeVisible()
    expect(writes.map((write) => [write.method, write.path])).toEqual([
      ['POST', '/api/auth/devices/aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa/revoke'],
    ])
    expect(writes[0]!.origin).toBe(new URL(page.url()).origin)
  })

  test('direct saves send an address and image bytes only to Violet', async ({ page }) => {
    await mockLibraryApi(page)
    const writes = await mockSettingsBackend(page)
    const otherOrigins: string[] = []
    page.on('request', (request) => {
      const origin = new URL(request.url()).origin
      if (origin !== 'http://localhost:4173') otherOrigins.push(request.url())
    })

    await page.goto('/')
    await page.getByRole('link', { name: 'Save to Vault' }).click()
    await expect(page).toHaveURL('/save')
    await expect(page.getByRole('heading', { level: 1, name: 'Save to Vault' })).toBeFocused()

    await page.getByLabel('Page address').fill('https://example.org/article')
    await page.getByRole('button', { name: 'Save Page' }).click()
    const pageSection = page.getByRole('region', { name: 'Save a webpage' })
    await expect(pageSection.getByRole('link', { name: 'Open the saved item' })).toHaveAttribute(
      'href',
      `/items/${savedId}`,
    )

    await page.locator('input[type="file"]').setInputFiles({
      name: 'harbor.png',
      mimeType: 'image/png',
      buffer: thumbnailPng,
    })
    const imageSection = page.getByRole('region', { name: 'Save an image' })
    await expect(imageSection.getByRole('img', { name: 'The image you chose' })).toBeVisible()
    await imageSection.getByRole('button', { name: 'Save Image' }).click()
    await expect(imageSection.getByRole('link', { name: 'Open the saved item' })).toBeVisible()

    await page.getByRole('link', { name: 'Back to Library' }).click()
    await expect(page).toHaveURL('/')

    const [urlSave, imageSave] = writes
    expect(urlSave!.path).toBe('/api/library/save/url')
    expect(JSON.parse(urlSave!.body!.toString())).toEqual({ url: 'https://example.org/article' })
    expect(imageSave!.path).toBe('/api/library/save/image')
    expect(imageSave!.contentType).toBe('image/png')
    expect(imageSave!.body!.equals(thumbnailPng)).toBe(true)
    for (const write of writes) expect(write.origin).toBe('http://localhost:4173')
    expect(otherOrigins).toEqual([])
  })
})
