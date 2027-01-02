import { expect, test } from '@playwright/test'
import type { Page, Route } from '@playwright/test'
import { mockAuthApi } from './authApiMock.ts'
import { mockLibraryApi, thumbnailPng } from './libraryApiMock.ts'

const savedId = '00000000-0000-4000-8000-0000000000aa'
const providerSettingsPath = '/api/auth/deep-enrichment/settings'

/** A write the page sent, with the headers the backend checks. */
interface RecordedWrite {
  method: string
  path: string
  origin: string | undefined
  contentType: string | undefined
  body: Buffer | null
}

/** One provider payload in a `PUT /api/auth/deep-enrichment/settings` request. */
interface ProviderInput {
  baseUrl: string
  model: string
  apiKeyAction: 'keep' | 'replace' | 'clear'
  apiKey?: string
  dimensions?: number
  sendDimensions?: boolean
}

/** Payload sent to `PUT /api/auth/deep-enrichment/settings`. */
interface ProviderSettingsInput {
  vision: ProviderInput | null
  embeddings: ProviderInput | null
  sendsSearchQueries?: boolean
}

/** One configured provider reported by `GET /api/auth/deep-enrichment/settings`, without its API key. */
interface ProviderView {
  baseUrl: string
  model: string
  dimensions: number | null
  sendDimensions: boolean | null
  hasApiKey: boolean
}

/** Response body of `GET` and `PUT /api/auth/deep-enrichment/settings`. */
interface ProviderSettingsView {
  management: 'Deployment' | 'Owner' | 'Unavailable'
  status: 'Off' | 'Active' | 'Inactive' | 'Blocked'
  revision: number | null
  lastRebuildAt: string | null
  canStoreApiKeys: boolean
  vision: ProviderView | null
  embeddings: ProviderView | null
  sendsSearchQueries: boolean
}

/** Normalizes a base URL the way the server stores it: lowercase origin, default port dropped, one trailing slash. */
function canonicalizeBaseUrl(rawUrl: string): string {
  const url = new URL(rawUrl)
  return `${url.origin}${url.pathname.replace(/\/+$/, '')}/`
}

/** Computes the stored provider view after a save, tracking only whether an API key is set. */
function toStoredProvider(
  input: ProviderInput | null,
  previous: ProviderView | null,
): ProviderView | null {
  if (input === null) return null
  const baseUrl = canonicalizeBaseUrl(input.baseUrl)
  return {
    baseUrl,
    model: input.model,
    dimensions: input.dimensions ?? null,
    sendDimensions: input.sendDimensions ?? null,
    hasApiKey:
      input.apiKeyAction === 'replace' ||
      (input.apiKeyAction === 'keep' &&
        previous?.hasApiKey === true &&
        previous.baseUrl === baseUrl),
  }
}

/** Asserts every write to `path` used `PUT` from `expectedOrigin` and returns the parsed JSON bodies. */
function expectPutBodies(writes: RecordedWrite[], path: string, expectedOrigin: string): unknown[] {
  return writes
    .filter((write) => write.path === path)
    .map((write) => {
      expect(write.method).toBe('PUT')
      expect(write.origin).toBe(expectedOrigin)
      return JSON.parse(write.body!.toString())
    })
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
  let providerSettings: ProviderSettingsView = {
    management: 'Owner',
    status: 'Off',
    revision: null,
    lastRebuildAt: null,
    canStoreApiKeys: true,
    vision: null,
    embeddings: null,
    sendsSearchQueries: false,
  }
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
  await page.route(`**${providerSettingsPath}`, async (route) => {
    if (route.request().method() === 'PUT') {
      await record(route)
      const input = route.request().postDataJSON() as ProviderSettingsInput
      const vision = toStoredProvider(input.vision, providerSettings.vision)
      const embeddings = toStoredProvider(input.embeddings, providerSettings.embeddings)
      providerSettings = {
        ...providerSettings,
        status: vision === null && embeddings === null ? 'Off' : 'Active',
        revision: (providerSettings.revision ?? 0) + 1,
        vision,
        embeddings,
        // Query embeddings default to true when omitted and reset to false when embeddings are off.
        sendsSearchQueries: embeddings !== null && (input.sendsSearchQueries ?? true),
      }
    }
    await json(route, 200, providerSettings)
  })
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

    expect(expectPutBodies(writes, '/api/settings', new URL(page.url()).origin)).toEqual([
      {
        streamTtlDays: 14,
        visualSnapshotsEnabled: true,
      },
    ])

    await page.reload()
    await expect(days).toHaveValue('14')
    await expect(screenshots).toBeChecked()
  })

  test('the owner saves a custom AI endpoint and chooses whether search uses it', async ({
    page,
  }) => {
    await page.emulateMedia({ reducedMotion: 'reduce' })
    const writes = await mockSettingsBackend(page)
    const apiKey = 'sk-e2e-never-shown-again'

    await page.goto('/settings')
    const pageOrigin = new URL(page.url()).origin
    const form = page.getByRole('form', { name: 'AI enrichment' })
    const visionGroup = form.getByRole('group', { name: 'Image descriptions' })
    const embeddingsGroup = form.getByRole('group', { name: 'Text embeddings' })
    const dimensionsInput = embeddingsGroup.getByLabel('Dimensions', { exact: true })
    const searchQueriesSwitch = embeddingsGroup.getByRole('switch', {
      name: 'Use this provider for search queries',
    })
    const keepKeyRadio = embeddingsGroup.getByRole('radio', { name: 'Keep the saved key' })
    const saveButton = form.getByRole('button', { name: 'Save AI Providers' })
    const saveStatus = form.getByRole('status')

    await visionGroup.getByRole('switch', { name: 'Use a provider for image descriptions' }).click()
    await visionGroup.getByLabel('Endpoint').fill('https://api.example.com:443/v1')
    await visionGroup.getByLabel('Model name').fill('vision-model')

    // Turning embeddings on when none are saved yet defaults query embeddings to on.
    await embeddingsGroup
      .getByRole('switch', { name: 'Use a provider for text embeddings' })
      .click()
    await expect(searchQueriesSwitch).toBeChecked()
    await embeddingsGroup.getByLabel('Endpoint').fill('http://embeddings.lan:11434/v1')
    await embeddingsGroup.getByLabel('Model name').fill('nomic-embed-text')
    await dimensionsInput.fill('768')
    await embeddingsGroup.getByRole('radio', { name: 'Enter a key' }).click()
    await embeddingsGroup.getByLabel('New API key').fill(apiKey)

    await saveButton.click()
    await expect(saveStatus).toHaveText('AI provider settings saved.')
    expect(expectPutBodies(writes, providerSettingsPath, pageOrigin)).toEqual([
      {
        vision: {
          baseUrl: 'https://api.example.com:443/v1',
          model: 'vision-model',
          apiKeyAction: 'clear',
        },
        embeddings: {
          baseUrl: 'http://embeddings.lan:11434/v1',
          model: 'nomic-embed-text',
          apiKeyAction: 'replace',
          apiKey,
          dimensions: 768,
          sendDimensions: false,
        },
        sendsSearchQueries: true,
      },
    ])
    expect(await page.content()).not.toContain(apiKey)

    await page.reload()
    await expect(visionGroup.getByLabel('Endpoint')).toHaveValue('https://api.example.com/v1/')
    await expect(embeddingsGroup.getByLabel('Endpoint')).toHaveValue(
      'http://embeddings.lan:11434/v1/',
    )
    await expect(dimensionsInput).toHaveValue('768')
    await expect(keepKeyRadio).toBeChecked()
    await expect(searchQueriesSwitch).toBeChecked()
    expect(await page.content()).not.toContain(apiKey)

    await searchQueriesSwitch.click()
    await saveButton.click()
    await expect(saveStatus).toHaveText('AI provider settings saved.')
    const providerSaves = expectPutBodies(writes, providerSettingsPath, pageOrigin)
    expect(providerSaves).toHaveLength(2)
    expect(providerSaves[1]).toEqual({
      vision: {
        baseUrl: 'https://api.example.com/v1/',
        model: 'vision-model',
        apiKeyAction: 'clear',
      },
      embeddings: {
        baseUrl: 'http://embeddings.lan:11434/v1/',
        model: 'nomic-embed-text',
        apiKeyAction: 'keep',
        dimensions: 768,
        sendDimensions: false,
      },
      sendsSearchQueries: false,
    })

    await page.reload()
    await expect(searchQueriesSwitch).not.toBeChecked()
    await expect(keepKeyRadio).toBeChecked()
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
