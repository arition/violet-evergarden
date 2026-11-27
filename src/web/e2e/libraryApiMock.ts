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
  collections: { id: string; name: string }[]
}

/** A collection or tag with its item count, as the facets and collection routes list them. */
export interface MockLibraryFacet {
  id: string
  name: string
  itemCount: number
}

/** Sidebar entries, shaped like `GET /api/library/facets` returns them. */
export interface MockLibraryFacets {
  collections: MockLibraryFacet[]
  tags: MockLibraryFacet[]
}

interface LibraryMockOptions {
  /** Answers an items request from its query. Defaults to an empty library. */
  items?: (query: URLSearchParams) => { items: MockLibraryItem[]; nextCursor: string | null }
  /** Sidebar entries, or a function that reads them on every request so they can change. */
  facets?: MockLibraryFacets | (() => MockLibraryFacets)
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
      json:
        typeof options.facets === 'function'
          ? options.facets()
          : (options.facets ?? { collections: [], tags: [] }),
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

/**
 * Adds the single-item read fields to a listed item: no reader text, archives, tags or collections
 * by default.
 */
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
    collections: [],
    ...overrides,
  }
}

/** One write the collection mock received. */
export interface MockCollectionWrite {
  method: string
  path: string
  body: unknown
}

/**
 * Answers the collection routes from an in-memory list that creates, renames and deletes
 * change, the way the backend would. Returns the live list, for the facets and item mocks to
 * read, and every write in order.
 */
export async function mockCollectionsApi(page: Page, initial: MockLibraryFacet[] = []) {
  const collections = [...initial]
  const writes: MockCollectionWrite[] = []
  let createdCount = 0
  await page.route(/\/api\/library\/collections(\/[^/?]+)?$/, async (route) => {
    const request = route.request()
    const path = new URL(request.url()).pathname
    const body = request.postData() ? JSON.parse(request.postData()!) : undefined
    if (request.method() === 'GET') {
      await route.fulfill({
        status: 200,
        headers: { 'Cache-Control': 'no-store' },
        json: collections,
      })
      return
    }
    writes.push({ method: request.method(), path, body })
    if (request.method() === 'POST') {
      createdCount += 1
      const created = {
        id: `c0000000-0000-4000-8000-${String(createdCount).padStart(12, '0')}`,
        name: body.name,
        itemCount: 0,
      }
      collections.push(created)
      collections.sort((a, b) => a.name.localeCompare(b.name))
      await route.fulfill({ status: 201, json: created })
      return
    }
    const index = collections.findIndex((collection) => path.endsWith(`/${collection.id}`))
    if (index === -1) {
      await route.fulfill({ status: 404 })
      return
    }
    if (request.method() === 'PUT') {
      collections[index] = { ...collections[index]!, name: body.name }
      collections.sort((a, b) => a.name.localeCompare(b.name))
    } else {
      collections.splice(index, 1)
    }
    await route.fulfill({ status: 204 })
  })
  return { collections, writes }
}
