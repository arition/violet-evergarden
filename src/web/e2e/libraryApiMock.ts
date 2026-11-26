import type { Page } from '@playwright/test'

/** One listed capture, shaped like `GET /api/library/items` returns it. */
export interface MockLibraryItem {
  id: string
  kind: 'Webpage' | 'Image'
  tier: 'Stream' | 'Vault'
  title: string | null
  canonicalUrl: string | null
  domain: string | null
  capturedAt: string
  expiresAt: string | null
  isFavorite: boolean
  excerpt: string | null
  preview: { assetId: string; width: number; height: number; hasThumbnail: boolean } | null
}

/** One capture, shaped like `GET /api/library/items/{id}` returns it. */
export interface MockLibraryItemDetail extends MockLibraryItem {
  readableMarkdown: string | null
  hasHtmlSnapshot: boolean
  hasVisualSnapshot: boolean
  tags: { id: string; name: string; source: 'manual' | 'ai' }[]
}

/** Sidebar entries, shaped like `GET /api/library/facets` returns them. */
export interface MockLibraryFacets {
  collections: { id: string; name: string; itemCount: number }[]
  tags: { id: string; name: string; itemCount: number }[]
}

interface LibraryMockOptions {
  /** Answers an items request from its query. Defaults to an empty library. */
  items?: (query: URLSearchParams) => { items: MockLibraryItem[]; nextCursor: string | null }
  facets?: MockLibraryFacets
  /**
   * Server-sent event frames for the first stream request, sent once the promise resolves.
   * Without it the stream only connects. Each stream asks the browser to wait ten minutes
   * before reconnecting, so a test sees exactly the frames it scripted.
   */
  events?: Promise<string>
}

/** A 2x1 PNG standing in for every WebP thumbnail. */
export const thumbnailPng = Buffer.from(
  'iVBORw0KGgoAAAANSUhEUgAAAAIAAAABCAIAAAB7QOjdAAAAD0lEQVR4nGOI0ow/seUOAAkIAzsvjON0AAAAAElFTkSuQmCC',
  'base64',
)

/**
 * Answers the workspace's library, thumbnail and live event routes with synthetic data and
 * returns the query of every items request in order.
 */
export async function mockLibraryApi(page: Page, options: LibraryMockOptions = {}) {
  const itemQueries: URLSearchParams[] = []
  await page.route('**/api/library/items?*', async (route) => {
    const query = new URL(route.request().url()).searchParams
    itemQueries.push(query)
    await route.fulfill({
      status: 200,
      headers: { 'Cache-Control': 'no-store' },
      json: options.items?.(query) ?? { items: [], nextCursor: null },
    })
  })
  await page.route('**/api/library/facets', (route) =>
    route.fulfill({
      status: 200,
      headers: { 'Cache-Control': 'no-store' },
      json: options.facets ?? { collections: [], tags: [] },
    }),
  )
  await page.route('**/api/media/*/thumbnail', (route) =>
    route.fulfill({ status: 200, contentType: 'image/png', body: thumbnailPng }),
  )
  let streamCount = 0
  await page.route('**/api/events/stream', async (route) => {
    streamCount += 1
    const frames = streamCount === 1 && options.events ? await options.events : ''
    await route.fulfill({
      status: 200,
      headers: { 'Content-Type': 'text/event-stream', 'Cache-Control': 'no-store' },
      body: `retry: 600000\n: connected\n\n${frames}`,
    })
  })
  return itemQueries
}

/** Builds a listed item with defaults for the fields a test does not care about. */
export function mockLibraryItem(
  overrides: Partial<MockLibraryItem> & Pick<MockLibraryItem, 'id' | 'title'>,
): MockLibraryItem {
  return {
    kind: 'Webpage',
    tier: 'Vault',
    canonicalUrl: 'https://fixtures.test/page',
    domain: 'fixtures.test',
    capturedAt: '2026-03-01T12:00:00Z',
    expiresAt: null,
    isFavorite: false,
    excerpt: null,
    preview: null,
    ...overrides,
  }
}

/** Adds the single-item read fields to a listed item: no reader text, archives or tags by default. */
export function mockItemDetail(
  item: MockLibraryItem,
  overrides: Partial<MockLibraryItemDetail> = {},
): MockLibraryItemDetail {
  return {
    ...item,
    readableMarkdown: null,
    hasHtmlSnapshot: false,
    hasVisualSnapshot: false,
    tags: [],
    ...overrides,
  }
}
