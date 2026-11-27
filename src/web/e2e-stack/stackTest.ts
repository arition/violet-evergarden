import { createHash } from 'node:crypto'
import { expect, test as base } from '@playwright/test'
import type { APIRequestContext, PlaywrightWorkerArgs } from '@playwright/test'
import type { MockLibraryItem, MockLibraryItemDetail } from '../e2e/libraryApiMock.ts'
import { readStackState } from './stackState.ts'
import type { StackState } from './stackState.ts'

/** One listed capture, as `GET /api/library/items` returns it. */
export type LibraryItem = MockLibraryItem

/** One capture, as `GET /api/library/items/{id}` returns it. */
export type LibraryItemDetail = MockLibraryItemDetail

/** One search result, from the hybrid or the image search routes. */
export interface SearchHit {
  id: string
  kind: 'Webpage' | 'Image'
  tier: 'Stream' | 'Vault'
  title: string | null
  sourcePageId: string | null
  sourcePageUrl: string | null
  preview: { assetId: string } | null
  matchKind?: 'Exact' | 'NearDuplicate' | 'Visual'
}

/** Fixtures shared by the stack tests. */
interface StackFixtures {
  /** API client signed in as the owner, sending the exact `Origin` the owner routes require. */
  ownerApi: APIRequestContext
}

/** Worker-scoped fixture holding the running stack's connection details and secrets. */
interface StackWorkerFixtures {
  stack: StackState
}

/**
 * Playwright `test` bound to the running stack. Browser contexts trust the stack's certificate
 * through the SPKI allowlist in the config and start signed in as the owner.
 */
export const test = base.extend<StackFixtures, StackWorkerFixtures>({
  stack: [
    // oxlint-disable-next-line no-empty-pattern
    async ({}, use) => {
      await use(readStackState())
    },
    { scope: 'worker' },
  ],
  ownerApi: async ({ playwright, stack }, use) => {
    const api = await createOwnerApi(playwright, stack)
    await use(api)
    await api.dispose()
  },
})

export { expect }

/** Creates an API client signed in as the owner with the required `Origin` header. */
export function createOwnerApi(playwright: PlaywrightWorkerArgs['playwright'], stack: StackState) {
  return playwright.request.newContext({
    baseURL: stack.origin,
    storageState: stack.ownerStorageStatePath,
    extraHTTPHeaders: { Origin: stack.origin },
  })
}

/** Lowercase hex SHA-256, the digest form Violet's capture routes use. */
export function sha256Hex(bytes: Buffer): string {
  return createHash('sha256').update(bytes).digest('hex')
}

/** A short random suffix that keeps titles and URLs unique within one run. */
export function uniqueSuffix(): string {
  return createHash('sha256').update(`${Date.now()}-${Math.random()}`).digest('hex').slice(0, 8)
}

/** Reads one capture through the owner API, or null when it no longer exists. */
export async function readItem(api: APIRequestContext, id: string) {
  const response = await api.get(`/api/library/items/${id}`)
  if (response.status() === 404) {
    return null
  }
  expect(response.status()).toBe(200)
  return (await response.json()) as LibraryItemDetail
}

/** Lists up to 60 of the newest captures in a tier and media filter. */
export async function listItems(
  api: APIRequestContext,
  filter: { tier?: string; media?: string } = {},
): Promise<LibraryItem[]> {
  const query = new URLSearchParams({ limit: '60', ...filter })
  const response = await api.get(`/api/library/items?${query}`)
  expect(response.status()).toBe(200)
  return ((await response.json()) as { items: LibraryItem[] }).items
}

/** Runs a hybrid (or keyword) text search through the owner API. */
export async function searchText(
  api: APIRequestContext,
  query: string,
  mode?: 'keyword',
): Promise<SearchHit[]> {
  const parameters = new URLSearchParams({ q: query, ...(mode ? { mode } : {}) })
  const response = await api.get(`/api/search?${parameters}`)
  expect(response.status()).toBe(200)
  return (await response.json()) as SearchHit[]
}

/** Runs an image search for raw bytes through the owner API. */
export async function searchByImage(
  api: APIRequestContext,
  bytes: Buffer,
  contentType = 'image/png',
): Promise<SearchHit[]> {
  const response = await api.post('/api/search/image', {
    data: bytes,
    headers: { 'Content-Type': contentType },
  })
  expect(response.status()).toBe(200)
  return (await response.json()) as SearchHit[]
}

/** Saves raw image bytes to Vault through the owner's direct save route. */
export async function saveImageToVault(api: APIRequestContext, bytes: Buffer, type = 'image/png') {
  const response = await api.post('/api/library/save/image', {
    data: bytes,
    headers: { 'Content-Type': type },
  })
  expect(response.status(), await response.text()).toBe(200)
  return (await response.json()) as { id: string; tier: 'Vault'; expiresAt: null }
}

/**
 * An API client with no cookies or headers. Playwright applies the project's `use` options,
 * including the owner's storage state, to new request contexts unless they are overridden.
 */
export function anonymousApi(playwright: PlaywrightWorkerArgs['playwright'], stack: StackState) {
  return playwright.request.newContext({
    baseURL: stack.origin,
    storageState: { cookies: [], origins: [] },
  })
}

/**
 * Creates a capture-scoped API client that authenticates with the given bearer token and carries
 * no cookies. Callers dispose the client.
 */
export function bearerApi(
  playwright: PlaywrightWorkerArgs['playwright'],
  stack: StackState,
  token: string,
) {
  return playwright.request.newContext({
    baseURL: stack.origin,
    storageState: { cookies: [], origins: [] },
    extraHTTPHeaders: { Authorization: `Bearer ${token}` },
  })
}

/**
 * Issues a capture-scoped Device Token through the owner API and returns a client that sends it
 * as the extension would. Callers dispose the client.
 */
export async function issueDevice(
  api: APIRequestContext,
  playwright: PlaywrightWorkerArgs['playwright'],
  stack: StackState,
  name: string,
) {
  const response = await api.post('/api/auth/devices/token', { data: { name } })
  expect(response.status()).toBe(200)
  const issued = (await response.json()) as { device: { id: string; name: string }; token: string }
  return { ...issued, api: await bearerApi(playwright, stack, issued.token) }
}

/** Waits for a condition the stack reaches asynchronously, such as background enrichment. */
export async function eventually<T>(
  read: () => Promise<T>,
  accept: (value: T) => boolean,
  options: { timeoutMs?: number; intervalMs?: number; message?: string } = {},
): Promise<T> {
  const deadline = Date.now() + (options.timeoutMs ?? 60_000)
  let last: T
  do {
    last = await read()
    if (accept(last)) {
      return last
    }
    await new Promise((resolve) => setTimeout(resolve, options.intervalMs ?? 1_000))
  } while (Date.now() < deadline)
  throw new Error(
    options.message ?? `Condition not met in time. Last value: ${JSON.stringify(last)}`,
  )
}
