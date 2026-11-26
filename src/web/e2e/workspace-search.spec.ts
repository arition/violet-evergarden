/// <reference lib="dom" />
// Page callbacks below run in the browser, so they use DOM types.
import { expect, test } from '@playwright/test'
import type { Page } from '@playwright/test'
import { mockAuthApi } from './authApiMock.ts'
import { mockItemDetail, mockLibraryApi, mockLibraryItem, thumbnailPng } from './libraryApiMock.ts'
import type { MockLibraryItem } from './libraryApiMock.ts'

const preview = {
  assetId: 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa',
  width: 1200,
  height: 800,
  hasThumbnail: true,
}
const harbor = mockLibraryItem({
  id: '00000000-0000-4000-8000-000000000001',
  kind: 'Image',
  title: 'Harbor at dusk',
  canonicalUrl: 'https://images.test/harbor.png',
  preview,
})
const essay = mockLibraryItem({
  id: '00000000-0000-4000-8000-000000000002',
  title: 'On field notes',
  canonicalUrl: 'https://notes.test/field',
  excerpt: 'Moss grows on the north side of every stone in the valley.',
})

/** An image hit found on `essay`, shaped like the search routes return it. */
const lighthouse = {
  id: '00000000-0000-4000-8000-000000000003',
  kind: 'Image',
  tier: 'Stream',
  title: 'Lighthouse photo',
  canonicalUrl: 'https://images.test/lighthouse.png',
  domain: 'images.test',
  sourcePageId: essay.id,
  sourcePageUrl: 'https://notes.test/field',
  preview: { ...preview, assetId: 'cccccccc-cccc-4ccc-8ccc-cccccccccccc' },
  matchKind: 'NearDuplicate',
  hammingDistance: 3,
  cosineSimilarity: 0.91,
}

/** Uploads and lookups the page sent to the search routes, as the server received them. */
interface SearchRequests {
  text: URLSearchParams[]
  uploads: { query: URLSearchParams; contentType: string | undefined; body: Buffer | null }[]
  similar: { path: string; query: URLSearchParams }[]
}

/** Answers every search route with `hits` and the item route with the matching library item. */
async function mockSearchApi(page: Page, hits: unknown[], items: MockLibraryItem[]) {
  const requests: SearchRequests = { text: [], uploads: [], similar: [] }
  await page.route('**/api/search?*', async (route) => {
    requests.text.push(new URL(route.request().url()).searchParams)
    await route.fulfill({ status: 200, json: hits })
  })
  await page.route('**/api/search/image?*', async (route) => {
    const request = route.request()
    requests.uploads.push({
      query: new URL(request.url()).searchParams,
      contentType: await request.headerValue('content-type').then((value) => value ?? undefined),
      body: request.postDataBuffer(),
    })
    await route.fulfill({ status: 200, json: hits })
  })
  await page.route('**/api/items/*/similar?*', async (route) => {
    const url = new URL(route.request().url())
    requests.similar.push({ path: url.pathname, query: url.searchParams })
    await route.fulfill({ status: 200, json: hits })
  })
  await page.route('**/api/library/items/*', async (route) => {
    const id = new URL(route.request().url()).pathname.split('/').at(-1)
    const item = items.find((candidate) => candidate.id === id)
    await route.fulfill(item ? { status: 200, json: mockItemDetail(item) } : { status: 404 })
  })
  return requests
}

test.describe('workspace search', () => {
  test.beforeEach(async ({ page }) => {
    await mockAuthApi(page, { 'GET /api/auth/session': { status: 204 } })
    await mockLibraryApi(page, { items: () => ({ items: [harbor, essay], nextCursor: null }) })
  })

  test('searches by text and jumps from an image hit to its source page', async ({ page }) => {
    const requests = await mockSearchApi(page, [lighthouse], [essay])
    await page.goto('/?layout=editorial')

    const box = page.getByRole('searchbox', { name: 'Search your library' })
    await box.fill('lighthouse at night')
    await box.press('Enter')

    const results = page.getByRole('list', { name: 'Search results' })
    await expect(
      page.getByRole('heading', { level: 2, name: 'Results for “lighthouse at night”' }),
    ).toBeVisible()
    await expect(results.getByRole('heading', { level: 3 })).toHaveText([/Lighthouse photo/])
    await expect(results).toContainText('Near duplicate')
    expect(requests.text.map((query) => query.get('q'))).toEqual(['lighthouse at night'])
    // The search never reaches the address bar.
    await expect(page).toHaveURL('/?layout=editorial')

    await results.getByRole('link', { name: /Source page/ }).click()
    await expect(page).toHaveURL(`/items/${essay.id}`)
    await expect(page.getByRole('heading', { level: 1, name: 'On field notes' })).toBeVisible()
    await expect(page.getByText('Moss grows on the north side')).toBeVisible()
    await expect(page.getByRole('link', { name: /Open Original/ })).toHaveAttribute(
      'href',
      'https://notes.test/field',
    )

    await page.getByRole('link', { name: 'Back to Library' }).click()
    await expect(page).toHaveURL('/?layout=editorial')
    await expect(page.getByRole('heading', { level: 2, name: /lighthouse at night/ })).toBeVisible()
    await expect(box).toHaveValue('lighthouse at night')

    await page.getByRole('button', { name: 'Clear Search' }).click()
    await expect(page.getByRole('list', { name: 'Items' })).toBeVisible()
    await expect(box).toBeFocused()
    await expect(box).toHaveValue('')
  })

  test('searches by a pasted, dropped or chosen image without saving it', async ({ page }) => {
    const requests = await mockSearchApi(page, [lighthouse], [])
    const ingested: string[] = []
    await page.route('**/api/ingest/**', async (route) => {
      ingested.push(route.request().url())
      await route.fulfill({ status: 500 })
    })
    await page.goto('/?media=Images')
    const box = page.getByRole('searchbox', { name: 'Search your library' })
    const heading = page.getByRole('heading', { level: 2, name: 'Matches for your image' })

    // Paste: the browser hands the copied image to the search box.
    await box.evaluate(
      (input, bytes) => {
        const data = new DataTransfer()
        data.items.add(new File([new Uint8Array(bytes)], 'copied.png', { type: 'image/png' }))
        input.dispatchEvent(
          new ClipboardEvent('paste', { clipboardData: data, bubbles: true, cancelable: true }),
        )
      },
      [...thumbnailPng],
    )
    await expect(heading).toBeVisible()
    await expect(page.getByRole('img', { name: 'Your search image' })).toHaveJSProperty(
      'naturalWidth',
      2,
    )
    await expect(page.getByRole('list', { name: 'Search results' })).toContainText(
      'Lighthouse photo',
    )
    expect(requests.uploads).toHaveLength(1)
    expect(requests.uploads[0]!.contentType).toBe('image/png')
    expect(requests.uploads[0]!.body?.equals(thumbnailPng)).toBe(true)
    expect(Object.fromEntries(requests.uploads[0]!.query)).toEqual({ tier: 'All', media: 'Images' })

    // Drop: a dragged file lands on the search bar.
    const dropped = await page.evaluateHandle(
      (bytes) => {
        const data = new DataTransfer()
        data.items.add(new File([new Uint8Array(bytes)], 'dropped.png', { type: 'image/png' }))
        return data
      },
      [...thumbnailPng],
    )
    const zone = box.locator('..')
    await zone.dispatchEvent('dragenter', { dataTransfer: dropped })
    await zone.dispatchEvent('dragover', { dataTransfer: dropped })
    await zone.dispatchEvent('drop', { dataTransfer: dropped })
    await expect.poll(() => requests.uploads.length).toBe(2)

    // Keyboard: the image button opens the file picker.
    const chooser = page.waitForEvent('filechooser')
    await page.getByRole('button', { name: 'Search by Image' }).focus()
    await page.keyboard.press('Enter')
    await (
      await chooser
    ).setFiles({ name: 'chosen.gif', mimeType: 'image/gif', buffer: Buffer.from('GIF89a') })
    await expect.poll(() => requests.uploads.length).toBe(3)
    expect(requests.uploads[2]!.contentType).toBe('image/gif')

    // A file that is not a supported image is refused before anything is sent.
    const chooserAgain = page.waitForEvent('filechooser')
    await page.getByRole('button', { name: 'Search by Image' }).click()
    await (
      await chooserAgain
    ).setFiles({ name: 'notes.txt', mimeType: 'text/plain', buffer: Buffer.from('hi') })
    await expect(page.getByRole('alert')).toHaveText('Use a JPEG, PNG, WebP or GIF image.')
    expect(requests.uploads).toHaveLength(3)
    expect(ingested).toEqual([])
  })

  test('finds similar images from a library card', async ({ page }) => {
    const requests = await mockSearchApi(page, [lighthouse], [])
    await page.goto('/?tier=Stream')

    await page
      .getByRole('list', { name: 'Items' })
      .getByRole('button', { name: 'Find Similar to Harbor at dusk' })
      .click()

    const heading = page.getByRole('heading', { level: 2, name: 'Similar to Harbor at dusk' })
    await expect(heading).toBeFocused()
    await expect(page.getByRole('list', { name: 'Search results' })).toContainText('Near duplicate')
    expect(requests.similar).toHaveLength(1)
    expect(requests.similar[0]!.path).toBe(`/api/items/${harbor.id}/similar`)
    expect(Object.fromEntries(requests.similar[0]!.query)).toEqual({
      tier: 'Stream',
      media: 'Everything',
      assetId: preview.assetId,
    })
  })
})
