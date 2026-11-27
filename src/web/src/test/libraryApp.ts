import { vi } from 'vitest'
import { DOMWrapper } from '@vue/test-utils'
import type { LibraryFacets, LibraryItem, LibraryItemDetail, LibraryPage } from '@/lib/libraryApi'
import type { ImageSearchHit, SearchHit } from '@/lib/searchApi'
import type { RecordedRequest, StubReply } from '@/test/authApp'

/**
 * Stands in for the browser's `EventSource`, which jsdom lacks. Tests reach the open streams
 * through `instances` and play server behavior on them.
 */
export class FakeEventSource extends EventTarget {
  static readonly CONNECTING = 0
  static readonly OPEN = 1
  static readonly CLOSED = 2
  static instances: FakeEventSource[] = []

  readonly url: string
  readyState = FakeEventSource.CONNECTING

  constructor(url: string | URL) {
    super()
    this.url = String(url)
    FakeEventSource.instances.push(this)
  }

  /** The browser connected and the server started the stream. */
  open() {
    this.readyState = FakeEventSource.OPEN
    this.dispatchEvent(new Event('open'))
  }

  /** The server sent a named event with a JSON body. */
  send(name: string, data: unknown) {
    this.dispatchEvent(new MessageEvent(name, { data: JSON.stringify(data) }))
  }

  /** The connection dropped (the browser retries) or the server refused it (the browser gives up). */
  fail(isFinal: boolean) {
    this.readyState = isFinal ? FakeEventSource.CLOSED : FakeEventSource.CONNECTING
    this.dispatchEvent(new Event('error'))
  }

  close() {
    this.readyState = FakeEventSource.CLOSED
  }

  /** The newest stream the app opened. */
  static get latest(): FakeEventSource {
    const latest = FakeEventSource.instances.at(-1)
    if (latest === undefined) throw new Error('The app has not opened an event stream.')
    return latest
  }
}

/** Installs `FakeEventSource` for one test. `vi.unstubAllGlobals()` removes it. */
export function stubEventSource() {
  FakeEventSource.instances = []
  vi.stubGlobal('EventSource', FakeEventSource)
}

let nextItemNumber = 0

/**
 * Builds a listed item. By default each call is captured one second before the previous one, so
 * items built in order are already newest first, as the backend lists them.
 */
export function libraryItem(overrides: Partial<LibraryItem> = {}): LibraryItem {
  nextItemNumber += 1
  const number = String(nextItemNumber).padStart(12, '0')
  return {
    id: `00000000-0000-4000-8000-${number}`,
    kind: 'Webpage',
    tier: 'Vault',
    title: `Fixture page ${nextItemNumber}`,
    canonicalUrl: `https://fixtures.test/page-${nextItemNumber}`,
    domain: 'fixtures.test',
    capturedAt: new Date(Date.UTC(2026, 2, 1, 12) - nextItemNumber * 1000).toISOString(),
    expiresAt: null,
    isFavorite: false,
    excerpt: null,
    preview: null,
    ...overrides,
  }
}

/**
 * Turns a listed item into the single-item read, with no reader text, archived outputs, tags or
 * collections unless `overrides` adds them.
 */
export function detailOf(
  item: LibraryItem,
  overrides: Partial<LibraryItemDetail> = {},
): LibraryItemDetail {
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

/** A `200` reply carrying one page of items. */
export function pageReply(items: LibraryItem[], nextCursor: string | null = null): StubReply {
  const page: LibraryPage = { items, nextCursor }
  return { status: 200, json: page }
}

/** A `200` reply carrying sidebar facets. */
export function facetsReply(facets: Partial<LibraryFacets> = {}): StubReply {
  return { status: 200, json: { collections: [], tags: [], ...facets } }
}

/** Builds a text search hit from a listed item, with no source page or preview by default. */
export function searchHit(overrides: Partial<SearchHit> = {}): SearchHit {
  const { id, kind, tier, title, canonicalUrl, domain } = libraryItem()
  return {
    id,
    kind,
    tier,
    title,
    canonicalUrl,
    domain,
    sourcePageId: null,
    sourcePageUrl: null,
    preview: null,
    ...overrides,
  }
}

/** Builds an image search hit: an image item with a preview, matched visually by default. */
export function imageSearchHit(overrides: Partial<ImageSearchHit> = {}): ImageSearchHit {
  const hit = searchHit({ kind: 'Image' })
  return {
    ...hit,
    preview: {
      assetId: hit.id.replace(/^0{8}/, 'aaaaaaaa'),
      width: 800,
      height: 600,
      hasThumbnail: true,
    },
    matchKind: 'Visual',
    hammingDistance: null,
    cosineSimilarity: 0.82,
    ...overrides,
  }
}

/**
 * Replaces the object URL functions with fakes, since jsdom has none, so a query image can be
 * previewed. Returns the URLs created and revoked. Call `restore()` after the test.
 */
export function stubObjectUrls() {
  const created: string[] = []
  const revoked: string[] = []
  const original = { create: URL.createObjectURL, revoke: URL.revokeObjectURL }
  URL.createObjectURL = () => {
    const url = `blob:test/${created.length + 1}`
    created.push(url)
    return url
  }
  URL.revokeObjectURL = (url) => {
    revoked.push(url)
  }
  return {
    created,
    revoked,
    restore() {
      URL.createObjectURL = original.create
      URL.revokeObjectURL = original.revoke
    },
  }
}

/** Requests with one method and path, in order. */
export function requestsTo(
  requests: RecordedRequest[],
  method: string,
  path: string,
): RecordedRequest[] {
  return requests.filter((request) => request.method === method && request.path === path)
}

/** Reads the query string of a recorded API request as an object. */
export function queryOf(request: RecordedRequest): Record<string, string> {
  return Object.fromEntries(new URL(request.url).searchParams)
}

/** A reply that waits until the test releases it. */
export function deferredReply() {
  let release!: (reply: StubReply) => void
  const reply = new Promise<StubReply>((resolve) => {
    release = resolve
  })
  return { reply, release }
}

/** Anything that can search its own subtree: the whole app or one part of it. */
export interface Searchable {
  findAll(selector: string): DOMWrapper<Element>[]
}

/** Finds the open dialog, which renders in a portal outside the app's root element. */
export function openDialog(role: 'dialog' | 'alertdialog' = 'dialog'): DOMWrapper<Element> {
  const dialog = document.body.querySelector(`[role="${role}"]`)
  if (dialog === null) throw new Error(`No open ${role}`)
  return new DOMWrapper(dialog)
}

/** Finds a `<button>` whose visible text starts with `name` (or equals `name` when `exact` is set). */
export function buttonNamed(
  root: Searchable,
  name: string,
  options: { exact?: boolean } = {},
): DOMWrapper<HTMLButtonElement> {
  const match = root
    .findAll('button')
    .find((candidate) =>
      options.exact ? candidate.text() === name : candidate.text().startsWith(name),
    )
  if (match === undefined) throw new Error(`No button named ${name}`)
  return match as DOMWrapper<HTMLButtonElement>
}

/** Finds an `<a>` whose visible text starts with `name`. */
export function linkStartingWith(root: Searchable, name: string): DOMWrapper<HTMLAnchorElement> {
  const match = root.findAll('a').find((candidate) => candidate.text().startsWith(name))
  if (match === undefined) throw new Error(`No link named ${name}`)
  return match as DOMWrapper<HTMLAnchorElement>
}

/** Reads the `<h3>` headings under `root`, stripping the hidden "opens in a new tab" text. */
export function cardHeadings(root: Searchable): string[] {
  return root.findAll('h3').map((heading) => heading.text().replace(/\s*\(opens.*$/, ''))
}
