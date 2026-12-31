import { flushPromises } from '@vue/test-utils'
import type { DOMWrapper, VueWrapper } from '@vue/test-utils'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { LibraryItemDetail } from '@/lib/libraryApi'
import {
  mountAppAt,
  sessionActive,
  sessionMissing,
  stubAuthApi,
  stubSecureContext,
} from '@/test/authApp'
import type { StubRoutes } from '@/test/authApp'
import {
  buttonNamed,
  deferredReply,
  detailOf,
  facetsReply,
  libraryItem,
  linkStartingWith,
  openDialog,
  pageReply,
  requestsTo,
  stubEventSource,
} from '@/test/libraryApp'

const page = detailOf(
  libraryItem({
    title: 'Tide tables',
    canonicalUrl: 'https://coast.test/tides',
    domain: 'coast.test',
    excerpt: 'High water arrives fifty minutes later each day.',
    preview: {
      assetId: 'bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb',
      width: 1200,
      height: 600,
      hasThumbnail: true,
    },
  }),
)
const itemPath = `/api/library/items/${page.id}`
const signedPath = `/api/auth/signed-links/snapshot/${page.id}`
const signature = 'ab'.repeat(32)
const signedUrl = `/api/snapshots/${page.id}/raw?exp=1772366700&sig=${signature}`

function stubItem(routes: StubRoutes) {
  return stubAuthApi({ 'GET /api/auth/session': sessionActive, ...routes })
}

/** A Vault page with reader text and both archived outputs. */
function archivedPage(overrides: Partial<LibraryItemDetail> = {}): LibraryItemDetail {
  return {
    ...page,
    readableMarkdown: '# Tides\n\nThe **spring** tide is highest.',
    hasHtmlSnapshot: true,
    hasVisualSnapshot: true,
    ...overrides,
  }
}

/** Finds a tab by its visible name. */
function tabNamed(wrapper: VueWrapper, name: string): DOMWrapper<Element> {
  const tab = wrapper.findAll('[role="tab"]').find((candidate) => candidate.text() === name)
  if (tab === undefined) throw new Error(`No tab named ${name}`)
  return tab
}

/** Selects a tab the way a mouse press does. */
async function openTab(wrapper: VueWrapper, name: string) {
  await tabNamed(wrapper, name).trigger('mousedown', { button: 0 })
  await flushPromises()
}

/** Finds a named list by the visible text of the heading it references. */
function listNamed(wrapper: VueWrapper, headingText: string): DOMWrapper<Element> {
  const list = wrapper.findAll('ul[aria-labelledby]').find((candidate) => {
    const id = candidate.attributes('aria-labelledby')
    return id !== undefined && wrapper.find(`[id="${id}"]`).text() === headingText
  })
  if (list === undefined) throw new Error(`No list named ${headingText}`)
  return list
}

describe('ItemView', () => {
  beforeEach(() => {
    stubSecureContext()
    stubEventSource()
  })
  afterEach(() => {
    vi.unstubAllGlobals()
    document.body.innerHTML = ''
  })

  it('shows one capture with its preview, excerpt and original link', async () => {
    const { requests } = stubItem({ [`GET ${itemPath}`]: { status: 200, json: page } })
    const { wrapper } = await mountAppAt(`/items/${page.id}`)
    await flushPromises()

    expect(requests.map((request) => request.path)).toContain(itemPath)
    expect(wrapper.get('h1').text()).toBe('Tide tables')
    expect(document.title).toBe('Tide tables · Violet Evergarden')
    expect(wrapper.text()).toContain('High water arrives fifty minutes later each day.')
    expect(wrapper.get('main img').attributes('src')).toBe(
      `/api/media/${page.preview!.assetId}/thumbnail`,
    )
    const original = linkStartingWith(wrapper, 'Open Original')
    expect(original.attributes('href')).toBe('https://coast.test/tides')
    expect(original.attributes('rel')).toBe('noopener noreferrer')
    expect(linkStartingWith(wrapper, 'Back to Library').attributes('href')).toBe('/')
    // A Vault page without archived outputs has nothing to promote and no view tabs.
    expect(wrapper.findAll('button').some((button) => button.text() === 'Promote to Vault')).toBe(
      false,
    )
    expect(wrapper.find('[role="tablist"]').exists()).toBe(false)
  })

  it('favorites a capture and keeps newer notes when a save finishes', async () => {
    const pending = deferredReply()
    const detail = archivedPage({ notes: 'Low tide' })
    const { requests } = stubItem({
      [`GET ${itemPath}`]: { status: 200, json: detail },
      [`PUT ${itemPath}/favorite`]: () => {
        detail.isFavorite = true
        return { status: 204 }
      },
      [`PUT ${itemPath}/notes`]: () => pending.reply,
    })
    const { wrapper } = await mountAppAt(`/items/${page.id}`)
    await flushPromises()
    const favorite = buttonNamed(wrapper, 'Favorite')
    await favorite.trigger('click')
    await flushPromises()
    expect(favorite.attributes('aria-pressed')).toBe('true')
    expect(requestsTo(requests, 'PUT', `${itemPath}/favorite`)[0]?.body).toEqual({
      isFavorite: true,
    })

    const notes = wrapper.get<HTMLTextAreaElement>('textarea[name="notes"]')
    expect(notes.element.value).toBe('Low tide')
    await notes.setValue('High tide')
    await buttonNamed(wrapper, 'Save Notes').trigger('click')
    await notes.setValue('High tide at noon')
    detail.notes = 'High tide'
    pending.release({ status: 204 })
    await flushPromises()
    expect(requestsTo(requests, 'PUT', `${itemPath}/notes`)[0]?.body).toEqual({
      notes: 'High tide',
    })
    expect(notes.element.value).toBe('High tide at noon')
  })

  it('links back to the library view the owner came from', async () => {
    stubItem({
      'GET /api/library/facets': facetsReply(),
      'GET /api/library/items': pageReply([]),
      [`GET ${itemPath}`]: { status: 200, json: page },
    })
    const { wrapper, router } = await mountAppAt('/?tier=Stream&media=Images')
    await flushPromises()

    await router.push(`/items/${page.id}`)
    await flushPromises()

    expect(linkStartingWith(wrapper, 'Back to Library').attributes('href')).toBe(
      '/?tier=Stream&media=Images',
    )
  })

  it('says when the capture is no longer in the library', async () => {
    stubItem({ [`GET ${itemPath}`]: { status: 404 } })
    const { wrapper } = await mountAppAt(`/items/${page.id}`)
    await flushPromises()

    expect(wrapper.get('h2').text()).toBe('This item isn’t in the library')
    expect(wrapper.find('main img').exists()).toBe(false)
  })

  it('offers a retry when the capture fails to load', async () => {
    stubItem({ [`GET ${itemPath}`]: [{ status: 503 }, { status: 200, json: page }] })
    const { wrapper } = await mountAppAt(`/items/${page.id}`)
    await flushPromises()

    expect(wrapper.get('[role="alert"]').text()).toContain('couldn’t load this item')
    await buttonNamed(wrapper, 'Try Again', { exact: true }).trigger('click')
    await flushPromises()

    expect(wrapper.get('h1').text()).toBe('Tide tables')
  })

  it('returns to sign-in and back here when the session has ended', async () => {
    stubItem({
      'GET /api/auth/session': [sessionActive, sessionMissing],
      [`GET ${itemPath}`]: { status: 401 },
    })
    const { router } = await mountAppAt(`/items/${page.id}`)

    await vi.waitFor(() => expect(router.currentRoute.value.name).toBe('login'))
    expect(router.currentRoute.value.query).toEqual({ next: `/items/${page.id}` })
  })

  it('ignores an answer for an earlier item when navigating to another item', async () => {
    const second = detailOf(libraryItem({ title: 'Northern lighthouses' }))
    const slow = deferredReply()
    const { requests } = stubItem({
      [`GET ${itemPath}`]: () => slow.reply,
      [`GET /api/library/items/${second.id}`]: { status: 200, json: second },
    })
    const { wrapper, router } = await mountAppAt(`/items/${page.id}`)

    await router.push(`/items/${second.id}`)
    await flushPromises()
    const firstItemRequest = requests.find((request) => request.path === itemPath)!
    expect(firstItemRequest.signal?.aborted).toBe(true)
    expect(wrapper.get('h1').text()).toBe('Northern lighthouses')

    slow.release({ status: 200, json: page, ignoreAbort: true })
    await flushPromises()

    expect(wrapper.get('h1').text()).toBe('Northern lighthouses')
    expect(document.title).toBe('Northern lighthouses · Violet Evergarden')
  })

  it('sends a path that is not an item ID home without asking for an item', async () => {
    const { requests } = stubItem({
      'GET /api/library/facets': facetsReply(),
      'GET /api/library/items': pageReply([]),
    })
    const { router } = await mountAppAt('/items/not-an-id')
    await flushPromises()

    expect(router.currentRoute.value.name).toBe('home')
    expect(requests.some((request) => request.path.startsWith('/api/library/items/'))).toBe(false)
  })

  describe('reader', () => {
    it('formats the page text without running its HTML or loading its images', async () => {
      const markdown = [
        '# Tide notes',
        '',
        'The **spring** tide is _highest_ near the [harbor](https://coast.test/harbor).',
        '',
        '- Low water',
        '- High water',
        '',
        '| Phase | Height |',
        '| :--- | ---: |',
        '| Spring | 4.8 m |',
        '',
        '<script>window.readerRan = true</script>',
        '',
        '<img src="https://tracker.test/pixel.png" onerror="window.readerRan = true">',
        '',
        '![Chart of the bay](https://coast.test/chart.png)',
        '',
        '[run me](javascript:window.readerRan=true) and [local](/api/auth/logout)',
      ].join('\n')
      const { requests } = stubItem({
        [`GET ${itemPath}`]: {
          status: 200,
          json: archivedPage({ readableMarkdown: markdown, preview: null }),
        },
      })
      const { wrapper } = await mountAppAt(`/items/${page.id}`)
      await flushPromises()

      const reader = wrapper.get('[role="tabpanel"]')
      expect(reader.get('h2').text()).toBe('Tide notes')
      expect(reader.get('strong').text()).toBe('spring')
      expect(reader.get('em').text()).toBe('highest')
      expect(reader.findAll('li').map((item) => item.text())).toEqual(['Low water', 'High water'])
      expect(reader.findAll('th').map((cell) => cell.attributes('scope'))).toEqual(['col', 'col'])
      expect(reader.findAll('td').map((cell) => cell.text())).toEqual(['Spring', '4.8 m'])
      const harbor = linkStartingWith(reader, 'harbor')
      expect(harbor.attributes()).toMatchObject({
        href: 'https://coast.test/harbor',
        target: '_blank',
        rel: 'noopener noreferrer',
        referrerpolicy: 'no-referrer',
      })

      // Raw HTML stays visible as text and creates no element.
      expect(reader.text()).toContain('<script>window.readerRan = true</script>')
      expect(reader.text()).toContain('onerror=')
      expect(reader.find('script').exists()).toBe(false)
      expect(wrapper.find('main img').exists()).toBe(false)
      expect((window as { readerRan?: boolean }).readerRan).toBeUndefined()

      // The image becomes a labelled link to the original instead of loading.
      const chart = linkStartingWith(reader, '[Image: Chart of the bay]')
      expect(chart.attributes('href')).toBe('https://coast.test/chart.png')

      // Script and same-site links keep their text but are not links.
      expect(reader.text()).toContain('run me')
      expect(reader.text()).toContain('local')
      const hrefs = reader.findAll('a').map((link) => link.attributes('href'))
      expect(hrefs).toEqual(['https://coast.test/harbor', 'https://coast.test/chart.png'])

      expect(requests.map((request) => request.path)).toEqual(['/api/auth/session', itemPath])
    })

    it('shows the reader text without tabs when the page has no archived outputs', async () => {
      stubItem({
        [`GET ${itemPath}`]: {
          status: 200,
          json: { ...page, tier: 'Stream', readableMarkdown: 'Only *reader* text here.' },
        },
      })
      const { wrapper } = await mountAppAt(`/items/${page.id}`)
      await flushPromises()

      expect(wrapper.find('[role="tablist"]').exists()).toBe(false)
      expect(wrapper.get('main em').text()).toBe('reader')
      // The excerpt repeats the start of the reader text, so only the reader is shown.
      expect(wrapper.text()).not.toContain('High water arrives fifty minutes later each day.')
    })
  })

  describe('snapshot', () => {
    it('frames the archived page through its signed link with an empty sandbox', async () => {
      const { requests } = stubItem({
        [`GET ${itemPath}`]: { status: 200, json: archivedPage() },
        [`POST ${signedPath}`]: { status: 200, json: { url: signedUrl } },
      })
      const { wrapper } = await mountAppAt(`/items/${page.id}`)
      await flushPromises()

      // The link is issued only when the owner opens the tab.
      expect(requestsTo(requests, 'POST', signedPath)).toHaveLength(0)
      await openTab(wrapper, 'Snapshot')

      expect(requestsTo(requests, 'POST', signedPath)).toHaveLength(1)
      const frame = wrapper.get('iframe').element as HTMLIFrameElement
      expect(frame.getAttribute('src')).toBe(signedUrl)
      expect(frame.getAttribute('sandbox')).toBe('')
      expect(frame.getAttribute('sandbox')).not.toContain('allow-same-origin')
      expect(frame.getAttribute('sandbox')).not.toContain('allow-scripts')
      expect(frame.getAttribute('referrerpolicy')).toBe('no-referrer')
      expect(frame.hasAttribute('allow')).toBe(false)
      expect(frame.getAttribute('title')).toBe('Archived snapshot of Tide tables')
    })

    it('refuses a link that names another item or origin and offers a retry', async () => {
      const otherItem = `/api/snapshots/${libraryItem().id}/raw?exp=1772366700&sig=${signature}`
      stubItem({
        [`GET ${itemPath}`]: { status: 200, json: archivedPage() },
        [`POST ${signedPath}`]: [
          { status: 200, json: { url: otherItem } },
          { status: 200, json: { url: `https://elsewhere.test${signedUrl}` } },
          { status: 200, json: { url: signedUrl } },
        ],
      })
      const { wrapper } = await mountAppAt(`/items/${page.id}`)
      await flushPromises()
      await openTab(wrapper, 'Snapshot')

      expect(wrapper.find('iframe').exists()).toBe(false)
      expect(wrapper.get('[role="alert"]').text()).toContain('couldn’t open the snapshot')
      expect(wrapper.text()).not.toContain('/api/snapshots/')

      await buttonNamed(wrapper, 'Try Again', { exact: true }).trigger('click')
      await flushPromises()
      expect(wrapper.find('iframe').exists()).toBe(false)

      await buttonNamed(wrapper, 'Try Again', { exact: true }).trigger('click')
      await flushPromises()
      expect(wrapper.get('iframe').attributes('src')).toBe(signedUrl)
    })

    it('explains when the server cannot sign snapshot links', async () => {
      stubItem({
        [`GET ${itemPath}`]: { status: 200, json: archivedPage() },
        [`POST ${signedPath}`]: { status: 503 },
      })
      const { wrapper } = await mountAppAt(`/items/${page.id}`)
      await flushPromises()
      await openTab(wrapper, 'Snapshot')

      expect(wrapper.get('[role="alert"]').text()).toContain('Snapshot viewing isn’t set up')
      expect(wrapper.find('iframe').exists()).toBe(false)
    })
  })

  it('shows the stored screenshot from its own route', async () => {
    stubItem({ [`GET ${itemPath}`]: { status: 200, json: archivedPage({ preview: null }) } })
    const { wrapper } = await mountAppAt(`/items/${page.id}`)
    await flushPromises()
    await openTab(wrapper, 'Screenshot')

    const screenshot = wrapper.get('main img')
    expect(screenshot.attributes('src')).toBe(`/api/library/items/${page.id}/screenshot`)
    expect(screenshot.attributes('alt')).toBe('Full-page screenshot of Tide tables')
    expect(screenshot.attributes('referrerpolicy')).toBe('no-referrer')
  })

  it('promotes a Stream capture to Vault in one click', async () => {
    const stream = { ...page, tier: 'Stream' as const, expiresAt: '2026-03-31T12:00:00Z' }
    const { requests } = stubItem({
      [`GET ${itemPath}`]: [
        { status: 200, json: stream },
        { status: 200, json: { ...page, tier: 'Vault', expiresAt: null } },
      ],
      [`PUT ${itemPath}/promote`]: { status: 204 },
    })
    const { wrapper } = await mountAppAt(`/items/${page.id}`)
    await flushPromises()
    expect(wrapper.get('main').text()).toContain('Expires')

    await buttonNamed(wrapper, 'Promote to Vault', { exact: true }).trigger('click')
    await flushPromises()

    expect(requestsTo(requests, 'PUT', `${itemPath}/promote`)).toHaveLength(1)
    expect(requestsTo(requests, 'GET', itemPath)).toHaveLength(2)
    expect(wrapper.findAll('button').some((button) => button.text() === 'Promote to Vault')).toBe(
      false,
    )
    expect(wrapper.get('main').text()).toContain('Moved to Vault.')
    expect(wrapper.get('main').text()).not.toContain('Expires')
    expect(document.activeElement?.textContent).toContain('Moved to Vault.')
  })

  describe('tags', () => {
    const harbor = { id: 'cccccccc-cccc-4ccc-8ccc-cccccccccccc', name: 'harbor' }
    const moon = { id: 'dddddddd-dddd-4ddd-8ddd-dddddddddddd', name: 'moon' }

    it('keeps manual and AI tags apart and accepts an AI tag', async () => {
      const { requests } = stubItem({
        [`GET ${itemPath}`]: [
          {
            status: 200,
            json: {
              ...page,
              tags: [
                { ...harbor, source: 'ai' },
                { ...harbor, source: 'manual' },
                { ...moon, source: 'ai' },
              ],
            },
          },
          {
            status: 200,
            json: {
              ...page,
              tags: [
                { ...harbor, source: 'ai' },
                { ...harbor, source: 'manual' },
                { ...moon, source: 'manual' },
              ],
            },
          },
        ],
        [`PUT ${itemPath}/tags/ai/${moon.id}/accept`]: { status: 204 },
      })
      const { wrapper } = await mountAppAt(`/items/${page.id}`)
      await flushPromises()

      const manual = listNamed(wrapper, 'Your tags')
      const suggested = listNamed(wrapper, 'Suggested by AI')
      expect(manual.findAll('li').map((tag) => tag.text())).toEqual(['harbor'])
      expect(suggested.findAll('li').map((tag) => tag.text())).toEqual([
        expect.stringContaining('harbor'),
        expect.stringContaining('moon'),
      ])
      expect(suggested.text()).toContain('(AI suggestion)')

      await buttonNamed(suggested.findAll('li')[1]!, 'Accept', {}).trigger('click')
      await flushPromises()

      expect(requestsTo(requests, 'PUT', `${itemPath}/tags/ai/${moon.id}/accept`)).toHaveLength(1)
      expect(
        listNamed(wrapper, 'Your tags')
          .findAll('li')
          .map((tag) => tag.text()),
      ).toEqual(['harbor', 'moon'])
      expect(
        listNamed(wrapper, 'Suggested by AI')
          .findAll('li')
          .map((tag) => tag.text()),
      ).toEqual([expect.stringContaining('harbor')])
      expect(wrapper.get('[role="status"]').text()).toBe('Accepted tag moon.')
    })

    it('adds a trimmed manual tag and removes one by its source', async () => {
      const { requests } = stubItem({
        [`GET ${itemPath}`]: [
          { status: 200, json: { ...page, tags: [{ ...harbor, source: 'manual' }] } },
          {
            status: 200,
            json: {
              ...page,
              tags: [
                { ...harbor, source: 'manual' },
                { ...moon, source: 'manual' },
              ],
            },
          },
          { status: 200, json: { ...page, tags: [{ ...moon, source: 'manual' }] } },
        ],
        [`POST ${itemPath}/tags/manual`]: { status: 204 },
        [`DELETE ${itemPath}/tags/manual/${harbor.id}`]: { status: 204 },
      })
      const { wrapper } = await mountAppAt(`/items/${page.id}`)
      await flushPromises()

      await wrapper.get('form').trigger('submit')
      expect(wrapper.get('[role="alert"]').text()).toBe('Enter a tag name.')
      expect(document.activeElement).toBe(wrapper.get('input[name="tag"]').element)
      expect(requestsTo(requests, 'POST', `${itemPath}/tags/manual`)).toHaveLength(0)

      await wrapper.get('input[name="tag"]').setValue('  moon ')
      expect(wrapper.find('[role="alert"]').exists()).toBe(false)
      await wrapper.get('form').trigger('submit')
      await flushPromises()
      expect(requestsTo(requests, 'POST', `${itemPath}/tags/manual`)[0]!.body).toEqual({
        name: 'moon',
      })
      expect((wrapper.get('input[name="tag"]').element as HTMLInputElement).value).toBe('')

      await wrapper.get('button[aria-label="Remove tag harbor"]').trigger('click')
      await flushPromises()
      expect(requestsTo(requests, 'DELETE', `${itemPath}/tags/manual/${harbor.id}`)).toHaveLength(1)
      expect(
        listNamed(wrapper, 'Your tags')
          .findAll('li')
          .map((tag) => tag.text()),
      ).toEqual(['moon'])
      expect(document.activeElement?.textContent?.trim()).toBe('Tags')
    })
  })

  describe('collections', () => {
    const boards = { id: 'eeeeeeee-eeee-4eee-8eee-eeeeeeeeeeee', name: 'Boards' }
    const shelf = { id: 'ffffffff-ffff-4fff-8fff-ffffffffffff', name: 'Shelf' }
    const trips = { id: '99999999-9999-4999-8999-999999999999', name: 'Trips' }
    const collectionsPath = `${itemPath}/collections`

    /** Finds the picker's checkbox for one collection by its label text. */
    function checkboxFor(name: string) {
      const label = openDialog()
        .findAll('label')
        .find((candidate) => candidate.text().startsWith(name))
      if (label === undefined) throw new Error(`No checkbox for ${name}`)
      return openDialog().get(`[id="${label.attributes('for')}"]`)
    }

    it('lists memberships that link to each collection and removes one', async () => {
      const { requests } = stubItem({
        [`GET ${itemPath}`]: [
          { status: 200, json: { ...page, collections: [boards, shelf] } },
          { status: 200, json: { ...page, collections: [shelf] } },
        ],
        [`POST ${collectionsPath}`]: { status: 204 },
      })
      const { wrapper } = await mountAppAt(`/items/${page.id}`)
      await flushPromises()

      const memberships = listNamed(wrapper, 'Collections')
      expect(memberships.findAll('li').map((chip) => chip.text())).toEqual(['Boards', 'Shelf'])
      expect(linkStartingWith(memberships, 'Shelf').attributes('href')).toBe(
        `/?collection=${shelf.id}`,
      )

      await wrapper.get('button[aria-label="Remove from Boards"]').trigger('click')
      await flushPromises()

      expect(requestsTo(requests, 'POST', collectionsPath)[0]!.body).toEqual({
        addTo: [],
        removeFrom: [boards.id],
      })
      expect(
        listNamed(wrapper, 'Collections')
          .findAll('li')
          .map((chip) => chip.text()),
      ).toEqual(['Shelf'])
      expect(document.activeElement?.textContent?.trim()).toBe('Collections')
    })

    it('changes only chosen memberships, keeping collections missing from the picker', async () => {
      const omitted = { id: '22222222-2222-4222-8222-222222222222', name: 'Zines' }
      const { requests } = stubItem({
        [`GET ${itemPath}`]: [
          { status: 200, json: { ...page, collections: [trips, omitted] } },
          { status: 200, json: { ...page, collections: [boards, shelf, omitted] } },
        ],
        'GET /api/library/collections': {
          status: 200,
          json: [
            { ...boards, itemCount: 3 },
            { ...shelf, itemCount: 0 },
            { ...trips, itemCount: 1 },
          ],
        },
        [`POST ${collectionsPath}`]: { status: 204 },
      })
      const { wrapper } = await mountAppAt(`/items/${page.id}`)
      await flushPromises()
      expect(wrapper.text()).not.toContain('Not in any collection yet.')

      await buttonNamed(wrapper, 'Choose Collections', { exact: true }).trigger('click')
      await flushPromises()

      expect(openDialog().text()).toContain('Choose collections')
      expect(checkboxFor('Boards').attributes('aria-checked')).toBe('false')
      expect(checkboxFor('Trips').attributes('aria-checked')).toBe('true')
      const save = buttonNamed(openDialog(), 'Save Collections', { exact: true })
      expect(save.attributes('disabled')).toBeDefined()

      await checkboxFor('Boards').trigger('click')
      await checkboxFor('Shelf').trigger('click')
      await checkboxFor('Trips').trigger('click')
      await buttonNamed(openDialog(), 'Save Collections', { exact: true }).trigger('click')
      await flushPromises()

      expect(requestsTo(requests, 'POST', collectionsPath)).toHaveLength(1)
      expect(requestsTo(requests, 'POST', collectionsPath)[0]!.body).toEqual({
        addTo: [boards.id, shelf.id],
        removeFrom: [trips.id],
      })
      await vi.waitFor(() => expect(document.body.querySelector('[role="dialog"]')).toBeNull())
      expect(
        listNamed(wrapper, 'Collections')
          .findAll('li')
          .map((chip) => chip.text()),
      ).toEqual(['Boards', 'Shelf', 'Zines'])
      expect(wrapper.findAll('[role="status"]').map((status) => status.text())).toContain(
        'Item added to 2 collections and removed from 1 collection.',
      )
    })

    it('keeps the picker open and changes nothing when a chosen collection was deleted', async () => {
      const { requests } = stubItem({
        [`GET ${itemPath}`]: { status: 200, json: page },
        'GET /api/library/collections': [
          { status: 200, json: [{ ...boards, itemCount: 0 }] },
          { status: 200, json: [] },
        ],
        [`POST ${collectionsPath}`]: { status: 404 },
      })
      const { wrapper } = await mountAppAt(`/items/${page.id}`)
      await flushPromises()
      expect(wrapper.text()).toContain('Not in any collection yet.')

      await buttonNamed(wrapper, 'Choose Collections', { exact: true }).trigger('click')
      await flushPromises()
      await checkboxFor('Boards').trigger('click')
      await buttonNamed(openDialog(), 'Save Collections', { exact: true }).trigger('click')
      await flushPromises()

      expect(requestsTo(requests, 'POST', collectionsPath)).toHaveLength(1)
      expect(openDialog().get('[role="alert"]').text()).toContain('Nothing changed')
      expect(openDialog().text()).toContain('No collections yet.')
      expect(
        buttonNamed(openDialog(), 'Save Collections', { exact: true }).attributes('disabled'),
      ).toBeDefined()
    })
  })
})
