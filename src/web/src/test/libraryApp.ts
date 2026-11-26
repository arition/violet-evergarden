import { vi } from 'vitest'
import type { LibraryFacets, LibraryItem, LibraryPage } from '@/lib/libraryApi'
import type { StubReply } from '@/test/authApp'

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

/** A `200` reply carrying one page of items. */
export function pageReply(items: LibraryItem[], nextCursor: string | null = null): StubReply {
  const page: LibraryPage = { items, nextCursor }
  return { status: 200, json: page }
}

/** A `200` reply carrying sidebar facets. */
export function facetsReply(facets: Partial<LibraryFacets> = {}): StubReply {
  return { status: 200, json: { collections: [], tags: [], ...facets } }
}
