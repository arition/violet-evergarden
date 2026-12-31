import { expect, test } from '@playwright/test'
import { mockAuthApi } from './authApiMock.ts'
import {
  mockCollectionsApi,
  mockItemDetail,
  mockLibraryApi,
  mockLibraryItem,
} from './libraryApiMock.ts'
import type { MockLibraryFacets } from './libraryApiMock.ts'

const readingList = {
  id: '11111111-1111-4111-8111-111111111111',
  name: 'Reading list',
  itemCount: 1,
}
const facets: MockLibraryFacets = {
  collections: [readingList],
  tags: [{ id: '22222222-2222-4222-8222-222222222222', name: 'lichen', itemCount: 3 }],
}

const harbor = mockLibraryItem({
  id: '00000000-0000-4000-8000-000000000001',
  kind: 'Image',
  tier: 'Stream',
  title: 'Harbor at dusk',
  canonicalUrl: 'https://images.test/harbor.png',
  capturedAt: '2026-03-02T12:00:00Z',
  expiresAt: '2026-04-01T12:00:00Z',
  preview: {
    assetId: 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa',
    width: 1200,
    height: 800,
    hasThumbnail: true,
  },
})
const essay = mockLibraryItem({
  id: '00000000-0000-4000-8000-000000000002',
  title: 'On field notes',
  excerpt: 'Moss grows on the north side of every stone in the valley.',
  capturedAt: '2026-03-01T12:00:00Z',
})
const collected = mockLibraryItem({
  id: '00000000-0000-4000-8000-000000000003',
  title: 'Collected essay',
  capturedAt: '2026-02-01T12:00:00Z',
})

test.describe('library workspace', () => {
  test('filters, switches layout and opens a collection', async ({ page }) => {
    await mockAuthApi(page, { 'GET /api/auth/session': { status: 204 } })
    const itemQueries = await mockLibraryApi(page, {
      facets,
      items: (query) => {
        if (query.get('collection') === readingList.id)
          return { items: [collected], nextCursor: null }
        if (query.get('tier') === 'Vault') return { items: [essay], nextCursor: null }
        return { items: [harbor, essay], nextCursor: null }
      },
    })

    await page.goto('/')
    await expect(page.getByRole('heading', { level: 1, name: 'Library' })).toBeVisible()
    const items = page.getByRole('list', { name: 'Items' })
    await expect(items.getByRole('heading', { level: 3 })).toHaveText([
      /Harbor at dusk/,
      /On field notes/,
    ])
    const thumbnail = page.getByRole('img', { name: 'Harbor at dusk' })
    await expect(thumbnail).toBeVisible()
    // The mock answers every thumbnail with a 2x1 PNG, so a decoded image is 2 pixels wide.
    await expect(thumbnail).toHaveJSProperty('naturalWidth', 2)

    await page.getByRole('button', { name: 'Vault', exact: true }).click()
    await expect(page).toHaveURL('/?tier=Vault')
    await expect(page.getByRole('button', { name: 'Vault', exact: true })).toHaveAttribute(
      'aria-pressed',
      'true',
    )
    await expect(items.getByRole('heading', { level: 3 })).toHaveText([/On field notes/])
    expect(itemQueries.at(-1)?.get('tier')).toBe('Vault')

    // Arrow keys move between layout options, and the choice keeps focus on the toggle.
    await page.getByRole('button', { name: 'Gallery' }).focus()
    await page.keyboard.press('ArrowRight')
    await expect(page.getByRole('button', { name: 'Editorial' })).toBeFocused()
    await page.keyboard.press('Enter')
    await expect(page).toHaveURL('/?tier=Vault&layout=editorial')
    await expect(page.getByRole('button', { name: 'Editorial' })).toBeFocused()
    const cards = page.locator('ol[aria-label="Items"]')
    await expect(cards).toContainText('Moss grows on the north side of every stone in the valley.')

    await page.getByRole('link', { name: /Reading list/ }).click()
    await expect(page).toHaveURL(`/?tier=Vault&layout=editorial&collection=${readingList.id}`)
    await expect(page.getByRole('heading', { level: 1, name: 'Reading list' })).toBeVisible()
    await expect(page.getByRole('link', { name: /Reading list/ })).toHaveAttribute(
      'aria-current',
      'page',
    )
    await expect(cards.getByRole('heading', { level: 3 })).toHaveText([/Collected essay/])
  })

  for (const layout of ['gallery', 'editorial']) {
    test(`promotes, opens the original and opens the item in the ${layout} layout`, async ({
      page,
      context,
    }) => {
      await mockAuthApi(page, { 'GET /api/auth/session': { status: 204 } })
      let currentHarbor = harbor
      await mockLibraryApi(page, {
        facets,
        items: () => ({
          items: [currentHarbor, essay],
          nextCursor: null,
        }),
      })
      await page.route(`**/api/library/items/${harbor.id}`, (route) =>
        route.fulfill({ status: 200, json: mockItemDetail(currentHarbor) }),
      )
      await page.route(`**/api/library/items/${harbor.id}/promote`, async (route) => {
        currentHarbor = { ...harbor, tier: 'Vault', expiresAt: null }
        await route.fulfill({ status: 204 })
      })
      await context.route('https://images.test/**', (route) =>
        route.fulfill({ status: 200, contentType: 'text/plain', body: 'original' }),
      )

      const libraryUrl = `/?layout=${layout}`
      await page.goto(libraryUrl)
      const card = page.getByRole('list', { name: 'Items' }).getByRole('listitem').first()

      // The card's link covers it, so real clicks must still reach the separate controls.
      const opened = page.waitForEvent('popup')
      await card.getByRole('link', { name: 'Open Original of Harbor at dusk' }).click()
      await expect(await opened).toHaveURL('https://images.test/harbor.png')
      await expect(page).toHaveURL(libraryUrl)

      await card.getByRole('button', { name: 'Promote to Vault for Harbor at dusk' }).click()
      await expect(card.getByRole('button', { name: /Promote/ })).toHaveCount(0)
      await expect(card.getByText('Vault', { exact: true })).toBeVisible()
      await expect(card.getByRole('link', { name: 'Harbor at dusk', exact: true })).toBeFocused()
      await expect(page).toHaveURL(libraryUrl)

      // A click on the picture lands on the card's link.
      const picture = (await card.getByRole('img').boundingBox())!
      await page.mouse.click(picture.x + picture.width / 2, picture.y + picture.height / 2)
      await expect(page).toHaveURL(`/items/${harbor.id}`)
      await expect(page.getByRole('heading', { level: 1, name: 'Harbor at dusk' })).toBeVisible()
    })
  }

  test('creates, renames and deletes collections from the sidebar with the keyboard', async ({
    page,
  }) => {
    await mockAuthApi(page, { 'GET /api/auth/session': { status: 204 } })
    const collections = await mockCollectionsApi(page, [readingList])
    await mockLibraryApi(page, {
      facets: () => ({ collections: collections.collections, tags: [] }),
      items: () => ({ items: [essay], nextCursor: null }),
    })

    await page.goto(`/?collection=${readingList.id}`)
    const sidebar = page.getByRole('navigation', { name: 'Collections and tags' })
    await expect(page.getByRole('heading', { level: 1, name: 'Reading list' })).toBeVisible()

    await sidebar.getByRole('button', { name: 'New collection' }).click()
    const dialog = page.getByRole('dialog', { name: 'New collection' })
    await expect(dialog.getByLabel('Collection name')).toBeFocused()
    await page.keyboard.type('  Moodboard ')
    await page.keyboard.press('Enter')
    await expect(dialog).toHaveCount(0)
    await expect(sidebar.getByRole('link', { name: /Moodboard/ })).toBeVisible()
    await expect(sidebar.getByRole('button', { name: 'New collection' })).toBeFocused()

    // The row menu opens from the keyboard and moves focus into its commands.
    await sidebar.getByRole('button', { name: 'Actions for Moodboard' }).focus()
    await page.keyboard.press('Enter')
    await expect(page.getByRole('menuitem', { name: 'Rename…' })).toBeFocused()
    await page.keyboard.press('Enter')
    const rename = page.getByRole('dialog', { name: 'Rename Moodboard' })
    await expect(rename.getByLabel('Collection name')).toHaveValue('Moodboard')
    await rename.getByLabel('Collection name').fill('Mood board')
    await rename.getByRole('button', { name: 'Rename Collection' }).click()
    await expect(sidebar.getByRole('link', { name: /Mood board/ })).toBeVisible()

    await sidebar.getByRole('button', { name: 'Actions for Reading list' }).click()
    await page.getByRole('menuitem', { name: 'Delete…' }).click()
    const confirm = page.getByRole('alertdialog', { name: 'Delete Reading list?' })
    await confirm.getByRole('button', { name: 'Keep Collection' }).click()
    await expect(confirm).toHaveCount(0)
    await expect(sidebar.getByRole('link', { name: /Reading list/ })).toBeVisible()

    await sidebar.getByRole('button', { name: 'Actions for Reading list' }).click()
    await page.getByRole('menuitem', { name: 'Delete…' }).click()
    await confirm.getByRole('button', { name: 'Delete Collection' }).click()
    await expect(page).toHaveURL('/')
    await expect(page.getByRole('heading', { level: 1, name: 'Library' })).toBeVisible()
    await expect(sidebar.getByRole('link', { name: /Reading list/ })).toHaveCount(0)
    await expect(sidebar.getByRole('heading', { name: 'Collections' })).toBeFocused()

    expect(collections.writes.map(({ method, body }) => ({ method, body }))).toEqual([
      { method: 'POST', body: { name: 'Moodboard' } },
      { method: 'PUT', body: { name: 'Mood board' } },
      { method: 'DELETE', body: undefined },
    ])
    expect(collections.writes[2]!.path).toBe(`/api/library/collections/${readingList.id}`)
  })

  test('opens the collections panel from a button on a narrow screen', async ({ page }) => {
    await page.setViewportSize({ width: 390, height: 844 })
    await mockAuthApi(page, { 'GET /api/auth/session': { status: 204 } })
    await mockLibraryApi(page, { facets, items: () => ({ items: [harbor], nextCursor: null }) })

    await page.goto('/')
    const reading = page.getByRole('link', { name: /Reading list/ })
    await expect(page.getByRole('heading', { level: 3, name: /Harbor at dusk/ })).toBeVisible()
    await expect(reading).toBeHidden()

    const toggle = page.getByRole('button', { name: 'Collections & Tags' })
    await toggle.click()
    await expect(toggle).toHaveAttribute('aria-expanded', 'true')
    await expect(reading).toBeVisible()
    const hasHorizontalScroll = await page.evaluate(
      'document.documentElement.scrollWidth > document.documentElement.clientWidth',
    )
    expect(hasHorizontalScroll).toBe(false)
  })

  for (const reducedMotion of ['no-preference', 'reduce'] as const) {
    test(`adds a capture announced on the live stream (reduced motion: ${reducedMotion})`, async ({
      page,
    }) => {
      await page.emulateMedia({ reducedMotion })
      const arrival = mockLibraryItem({
        id: '00000000-0000-4000-8000-000000000009',
        title: 'Captured just now',
        capturedAt: '2026-03-03T12:00:00.1234567+00:00',
      })
      let releaseEvents!: (frames: string) => void
      const events = new Promise<string>((resolve) => {
        releaseEvents = resolve
      })
      let hasArrived = false
      await mockAuthApi(page, { 'GET /api/auth/session': { status: 204 } })
      const itemQueries = await mockLibraryApi(page, {
        facets,
        events,
        items: () => ({
          items: hasArrived ? [arrival, harbor, essay] : [harbor, essay],
          nextCursor: null,
        }),
      })

      await page.goto('/')
      const headings = page.getByRole('list', { name: 'Items' }).getByRole('heading', { level: 3 })
      await expect(headings).toHaveText([/Harbor at dusk/, /On field notes/])

      hasArrived = true
      const data = JSON.stringify({ itemId: arrival.id })
      releaseEvents(
        `event: item-captured\ndata: ${data}\n\nevent: deep-enrichment-completed\ndata: ${data}\n\n`,
      )

      await expect(headings).toHaveText([/Captured just now/, /Harbor at dusk/, /On field notes/])
      await expect(page.getByRole('status').filter({ hasText: 'just arrived' })).toHaveText(
        '1 item just arrived',
      )
      // Two notices in one burst cause a single refresh after the first load.
      expect(itemQueries).toHaveLength(2)
      expect(itemQueries[1]?.get('tier')).toBe('All')
    })
  }
})
