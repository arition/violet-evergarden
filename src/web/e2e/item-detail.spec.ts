/// <reference lib="dom" />
// Page callbacks below run in the browser, so they use DOM types.
import { expect, test } from '@playwright/test'
import type { Page, Request } from '@playwright/test'
import { mockAuthApi } from './authApiMock.ts'
import {
  mockCollectionsApi,
  mockItemDetail,
  mockLibraryApi,
  mockLibraryItem,
  thumbnailPng,
} from './libraryApiMock.ts'
import type { MockLibraryFacet, MockLibraryItemDetail } from './libraryApiMock.ts'

const itemId = '00000000-0000-4000-8000-000000000042'
const harborTag = { id: 'cccccccc-cccc-4ccc-8ccc-cccccccccccc', name: 'harbor' }
const signedQuery = `exp=1772366700&sig=${'ab'.repeat(32)}`
const signedUrl = `/api/snapshots/${itemId}/raw?${signedQuery}`

const tideTables = mockItemDetail(
  mockLibraryItem({
    id: itemId,
    title: 'Tide tables',
    canonicalUrl: 'https://coast.test/tides',
    domain: 'coast.test',
  }),
  {
    readableMarkdown: [
      '# Spring tides',
      '',
      'Water rises **highest** after a new moon. See the [harbor office](https://coast.test/office).',
      '',
      '![Chart of the bay](https://tracker.test/chart.png)',
      '',
      '<img src="https://tracker.test/pixel.png" onerror="document.body.dataset.readerRan = \'yes\'">',
    ].join('\n'),
    hasHtmlSnapshot: true,
    hasVisualSnapshot: true,
  },
)

/**
 * Archived HTML whose script would mark both its own page and the workspace if it ran. Served
 * without the backend's sandbox CSP, so only the iframe's empty `sandbox` attribute stops it.
 */
const archivedHtml = `<!doctype html><html><body>
<p id="archived">Archived tide chart</p>
<script>
  document.body.insertAdjacentHTML('beforeend', '<p id="script-ran">script ran</p>')
  try { parent.document.body.dataset.snapshotTouched = 'yes' } catch {}
</script>
</body></html>`

/**
 * Serves one item through the detail and curation routes, recording every write. The item
 * changes the way the backend would after a promotion, tag or collection change; collection
 * names come from `collections`.
 */
async function mockItemRoutes(
  page: Page,
  initial: MockLibraryItemDetail,
  collections: MockLibraryFacet[] = [],
) {
  let item = initial
  const writes: { method: string; path: string; origin: string | undefined; body: unknown }[] = []
  await page.route(/\/api\/library\/items\/[^/?]+(\/.*)?$/, async (route) => {
    const request = route.request()
    const path = new URL(request.url()).pathname
    if (request.method() === 'GET' && path.endsWith('/screenshot')) {
      await route.fulfill({ status: 200, contentType: 'image/png', body: thumbnailPng })
      return
    }
    if (request.method() === 'GET') {
      await route.fulfill({ status: 200, headers: { 'Cache-Control': 'no-store' }, json: item })
      return
    }
    const body = request.postData() ? JSON.parse(request.postData()!) : undefined
    writes.push({
      method: request.method(),
      path,
      origin: (await request.headerValue('origin')) ?? undefined,
      body,
    })
    if (path.endsWith('/promote')) {
      item = { ...item, tier: 'Vault', expiresAt: null }
    } else if (path.endsWith(`/tags/ai/${harborTag.id}/accept`)) {
      item = { ...item, tags: [{ ...harborTag, source: 'manual' }] }
    } else if (path.endsWith('/collections')) {
      const memberIds = new Set(item.collections.map((collection) => collection.id))
      for (const id of body.addTo) memberIds.add(id)
      for (const id of body.removeFrom) memberIds.delete(id)
      item = {
        ...item,
        collections: collections
          .filter((collection) => memberIds.has(collection.id))
          .map(({ id, name }) => ({ id, name })),
      }
    } else if (path.endsWith('/tags/manual')) {
      item = {
        ...item,
        tags: [
          ...item.tags,
          { id: 'dddddddd-dddd-4ddd-8ddd-dddddddddddd', name: body.name, source: 'manual' },
        ],
      }
    }
    await route.fulfill({ status: 204 })
  })
  return writes
}

/** Records requests that leave the app's origin, which the item view must never make. */
function recordForeignRequests(page: Page): Request[] {
  const foreign: Request[] = []
  page.on('request', (request) => {
    if (new URL(request.url()).origin !== 'http://localhost:4173') foreign.push(request)
  })
  return foreign
}

test.describe('item detail', () => {
  test('frames the archived page with an empty sandbox through its signed link', async ({
    page,
  }) => {
    const authRequests = await mockAuthApi(page, {
      'GET /api/auth/session': { status: 204 },
      [`POST /api/auth/signed-links/snapshot/${itemId}`]: { status: 200, json: { url: signedUrl } },
    })
    await mockLibraryApi(page)
    await mockItemRoutes(page, tideTables)
    const snapshotRequests: { query: string; referer: string | undefined }[] = []
    await page.route('**/api/snapshots/*/raw?*', async (route) => {
      const request = route.request()
      snapshotRequests.push({
        query: new URL(request.url()).search,
        referer: (await request.headerValue('referer')) ?? undefined,
      })
      await route.fulfill({
        status: 200,
        contentType: 'text/html; charset=utf-8',
        body: archivedHtml,
      })
    })
    const foreign = recordForeignRequests(page)

    await page.goto(`/items/${itemId}`)
    await expect(page.getByRole('heading', { level: 1, name: 'Tide tables' })).toBeVisible()
    const readerTab = page.getByRole('tab', { name: 'Reader' })
    const snapshotTab = page.getByRole('tab', { name: 'Snapshot' })
    await readerTab.focus()
    await page.keyboard.press('ArrowRight')
    await expect(snapshotTab).toBeFocused()
    await expect(snapshotTab).toHaveAttribute('aria-selected', 'false')
    expect(authRequests.filter((request) => request.path.includes('/signed-links/'))).toHaveLength(
      0,
    )
    await page.keyboard.press('Enter')

    const frameElement = page.locator('iframe[title="Archived snapshot of Tide tables"]')
    await expect(frameElement).toHaveAttribute('sandbox', '')
    await expect(frameElement).toHaveAttribute('src', signedUrl)
    await expect(frameElement).toHaveAttribute('referrerpolicy', 'no-referrer')
    const frame = page.frameLocator('iframe[title="Archived snapshot of Tide tables"]')
    await expect(frame.locator('#archived')).toHaveText('Archived tide chart')
    // The archived script never ran: it neither changed its own page nor reached the workspace.
    await expect(frame.locator('#script-ran')).toHaveCount(0)
    expect(await page.evaluate(() => document.body.dataset.snapshotTouched)).toBeUndefined()
    // Control: the same document's script does run when it is not sandboxed.
    const control = await page.context().newPage()
    await control.setContent(archivedHtml)
    await expect(control.locator('#script-ran')).toHaveCount(1)
    await control.close()

    expect(snapshotRequests).toEqual([{ query: `?${signedQuery}`, referer: undefined }])
    const issuance = authRequests.filter((request) => request.path.includes('/signed-links/'))
    expect(issuance).toHaveLength(1)
    expect(issuance[0]!.method).toBe('POST')
    expect(issuance[0]!.headers.origin).toBe('http://localhost:4173')
    expect(foreign).toEqual([])
  })

  test('reads, promotes and curates tags without remote requests', async ({ page }) => {
    await mockAuthApi(page, { 'GET /api/auth/session': { status: 204 } })
    await mockLibraryApi(page)
    const writes = await mockItemRoutes(page, {
      ...tideTables,
      tier: 'Stream',
      expiresAt: '2026-04-01T12:00:00Z',
      hasHtmlSnapshot: false,
      hasVisualSnapshot: false,
      tags: [{ ...harborTag, source: 'ai' }],
    })
    const foreign = recordForeignRequests(page)

    await page.goto(`/items/${itemId}`)
    const main = page.getByRole('main')
    await expect(main.getByRole('heading', { level: 2, name: 'Spring tides' })).toBeVisible()
    await expect(main.getByRole('link', { name: /harbor office/ })).toHaveAttribute(
      'href',
      'https://coast.test/office',
    )
    await expect(main.getByRole('link', { name: /\[Image: Chart of the bay\]/ })).toBeVisible()
    await expect(main.getByText('onerror=', { exact: false })).toBeVisible()
    await expect(main.getByRole('img')).toHaveCount(0)
    expect(await page.evaluate(() => document.body.dataset.readerRan)).toBeUndefined()

    await main.getByRole('button', { name: 'Promote to Vault' }).click()
    await expect(main.getByText('Moved to Vault.')).toBeFocused()
    await expect(main.getByRole('button', { name: 'Promote to Vault' })).toHaveCount(0)
    await expect(main.getByText(/^Expires/)).toHaveCount(0)

    const suggested = main.getByRole('list', { name: 'Suggested by AI' })
    await expect(suggested.getByRole('listitem')).toHaveText([/harbor/])
    await suggested.getByRole('button', { name: 'Accept AI tag harbor' }).click()
    const yours = main.getByRole('list', { name: 'Your tags' })
    await expect(yours.getByRole('listitem')).toHaveText(['harbor'])
    await expect(suggested).toHaveCount(0)

    await main.getByLabel('Add a tag').fill('  neap tide ')
    await main.getByRole('button', { name: 'Add Tag' }).click()
    await expect(yours.getByRole('listitem')).toHaveText(['harbor', 'neap tide'])

    expect(
      writes.map(({ method, path, origin, body }) => ({ method, path, origin, body })),
    ).toEqual([
      {
        method: 'PUT',
        path: `/api/library/items/${itemId}/promote`,
        origin: 'http://localhost:4173',
        body: undefined,
      },
      {
        method: 'PUT',
        path: `/api/library/items/${itemId}/tags/ai/${harborTag.id}/accept`,
        origin: 'http://localhost:4173',
        body: undefined,
      },
      {
        method: 'POST',
        path: `/api/library/items/${itemId}/tags/manual`,
        origin: 'http://localhost:4173',
        body: { name: 'neap tide' },
      },
    ])
    expect(foreign).toEqual([])
  })

  test('adds the item to two collections at once and takes it out of one', async ({ page }) => {
    const boards = { id: 'eeeeeeee-eeee-4eee-8eee-eeeeeeeeeeee', name: 'Boards', itemCount: 4 }
    const shelf = { id: 'ffffffff-ffff-4fff-8fff-ffffffffffff', name: 'Shelf', itemCount: 0 }
    await mockAuthApi(page, { 'GET /api/auth/session': { status: 204 } })
    await mockLibraryApi(page)
    const { collections } = await mockCollectionsApi(page, [boards, shelf])
    const writes = await mockItemRoutes(page, tideTables, collections)

    await page.goto(`/items/${itemId}`)
    const main = page.getByRole('main')
    await expect(main.getByText('Not in any collection yet.')).toBeVisible()

    await main.getByRole('button', { name: 'Choose Collections' }).click()
    const picker = page.getByRole('dialog', { name: 'Choose collections' })
    await picker.getByRole('checkbox', { name: /Boards/ }).check()
    // Space toggles the focused checkbox, as it does for a native one.
    await picker.getByRole('checkbox', { name: /Shelf/ }).focus()
    await page.keyboard.press('Space')
    await expect(picker.getByRole('checkbox', { name: /Shelf/ })).toBeChecked()
    await picker.getByRole('button', { name: 'Save Collections' }).click()
    await expect(picker).toHaveCount(0)

    const memberships = main.getByRole('list', { name: 'Collections' })
    await expect(memberships.getByRole('listitem')).toHaveText(['Boards', 'Shelf'])
    await expect(memberships.getByRole('link', { name: 'Shelf' })).toHaveAttribute(
      'href',
      `/?collection=${shelf.id}`,
    )

    await main.getByRole('button', { name: 'Remove from Boards' }).click()
    await expect(memberships.getByRole('listitem')).toHaveText(['Shelf'])
    await expect(main.getByRole('heading', { level: 2, name: 'Collections' })).toBeFocused()

    expect(writes.map(({ method, path, body }) => ({ method, path, body }))).toEqual([
      {
        method: 'POST',
        path: `/api/library/items/${itemId}/collections`,
        body: { addTo: [boards.id, shelf.id], removeFrom: [] },
      },
      {
        method: 'POST',
        path: `/api/library/items/${itemId}/collections`,
        body: { addTo: [], removeFrom: [boards.id] },
      },
    ])
  })

  test('shows the stored screenshot from the same origin', async ({ page }) => {
    await mockAuthApi(page, { 'GET /api/auth/session': { status: 204 } })
    await mockLibraryApi(page)
    await mockItemRoutes(page, tideTables)

    await page.goto(`/items/${itemId}`)
    await page.getByRole('tab', { name: 'Screenshot' }).click()
    const screenshot = page.getByRole('img', { name: 'Full-page screenshot of Tide tables' })
    await expect(screenshot).toHaveAttribute('src', `/api/library/items/${itemId}/screenshot`)
    await expect(screenshot).toHaveJSProperty('naturalWidth', 2)
  })
})
