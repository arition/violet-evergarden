import { flushPromises } from '@vue/test-utils'
import type { VueWrapper } from '@vue/test-utils'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import {
  mountAppAt,
  sessionActive,
  sessionMissing,
  stubAuthApi,
  stubSecureContext,
} from '@/test/authApp'
import type { RecordedRequest, StubRoutes } from '@/test/authApp'
import {
  buttonNamed,
  cardHeadings,
  deferredReply,
  facetsReply,
  imageSearchHit,
  detailOf,
  libraryItem,
  linkStartingWith,
  pageReply,
  queryOf,
  searchHit,
  stubEventSource,
  stubObjectUrls,
} from '@/test/libraryApp'

const harbor = libraryItem({
  kind: 'Image',
  title: 'Harbor at dusk',
  preview: {
    assetId: 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa',
    width: 640,
    height: 480,
    hasThumbnail: true,
  },
})
const essay = libraryItem({ title: 'On field notes' })

/** Stubs the session, the library with `harbor` and `essay`, and any search routes. */
function stubWorkspace(routes: StubRoutes = {}) {
  return stubAuthApi({
    'GET /api/auth/session': sessionActive,
    'GET /api/library/facets': facetsReply(),
    'GET /api/library/items': pageReply([harbor, essay]),
    ...routes,
  })
}

function requestsTo(requests: RecordedRequest[], path: string) {
  return requests.filter((request) => request.path === path)
}

function searchBox(wrapper: VueWrapper) {
  return wrapper.get<HTMLInputElement>('input[type="search"]')
}

/** The headings of the results shown. */
function resultHeadings(wrapper: VueWrapper) {
  return cardHeadings(wrapper.get('ul[aria-label="Search results"]'))
}

async function searchFor(wrapper: VueWrapper, text: string) {
  await searchBox(wrapper).setValue(text)
  await wrapper.get('form').trigger('submit')
  await flushPromises()
}

/** Pastes clipboard files into the search box, as a browser does for a copied image. */
async function pasteFiles(wrapper: VueWrapper, files: File[]) {
  const event = new Event('paste', { bubbles: true, cancelable: true })
  Object.defineProperty(event, 'clipboardData', { value: { files } })
  searchBox(wrapper).element.dispatchEvent(event)
  await flushPromises()
  return event
}

/** Drags data over the search bar and drops it. `files` is empty for a dragged link. */
async function dropOnSearchBar(wrapper: VueWrapper, files: File[], types: string[]) {
  const zone = searchBox(wrapper).element.parentElement!
  const items = [
    ...files.map((file) => ({ kind: 'file', type: file.type })),
    ...types.map((type) => ({ kind: 'string', type })),
  ]
  for (const name of ['dragenter', 'dragover', 'drop']) {
    const event = new Event(name, { bubbles: true, cancelable: true })
    Object.defineProperty(event, 'dataTransfer', {
      value: { items, files, types, dropEffect: 'none' },
    })
    zone.dispatchEvent(event)
  }
  await flushPromises()
}

/** Chooses files in the image picker, the keyboard path to image search. */
async function chooseFiles(wrapper: VueWrapper, files: File[]) {
  const picker = wrapper.get<HTMLInputElement>('input[type="file"]')
  Object.defineProperty(picker.element, 'files', { value: files, configurable: true })
  await picker.trigger('change')
  await flushPromises()
}

function pngFile(name = 'query.png') {
  return new File([new Uint8Array([0x89, 0x50, 0x4e, 0x47])], name, { type: 'image/png' })
}

describe('HomeView search', () => {
  let objectUrls: ReturnType<typeof stubObjectUrls>

  beforeEach(() => {
    stubSecureContext()
    stubEventSource()
    objectUrls = stubObjectUrls()
  })
  afterEach(() => {
    objectUrls.restore()
    vi.unstubAllGlobals()
    document.body.innerHTML = ''
  })

  it('searches by text across the whole library and returns to browsing', async () => {
    const page = searchHit({ title: 'Bicycle repair notes' })
    const { requests } = stubWorkspace({ 'GET /api/search': { status: 200, json: [page] } })
    const { wrapper, router } = await mountAppAt('/?tier=Vault')
    await flushPromises()

    await searchFor(wrapper, '  red bicycle  ')

    expect(queryOf(requestsTo(requests, '/api/search')[0]!)).toEqual({ q: 'red bicycle' })
    expect(wrapper.get('main h2').text()).toBe('Results for “red bicycle”')
    expect(wrapper.text()).toContain('Text search covers the whole library.')
    expect(resultHeadings(wrapper)).toEqual(['Bicycle repair notes'])
    expect(wrapper.findAll('[role="status"]').map((status) => status.text())).toContain('1 match')
    // The search stays out of the address bar.
    expect(router.currentRoute.value.fullPath).toBe('/?tier=Vault')

    await buttonNamed(wrapper, 'Clear Search').trigger('click')
    await vi.waitFor(() => expect(wrapper.find('ul[aria-label="Items"]').exists()).toBe(true))
    expect(wrapper.find('ul[aria-label="Search results"]').exists()).toBe(false)
    expect(searchBox(wrapper).element.value).toBe('')
    expect(document.activeElement).toBe(searchBox(wrapper).element)
  })

  it('asks for words instead of sending a blank search', async () => {
    const { requests } = stubWorkspace()
    const { wrapper } = await mountAppAt('/')
    await flushPromises()

    await searchFor(wrapper, '   ')

    expect(requestsTo(requests, '/api/search')).toHaveLength(0)
    expect(wrapper.get('[role="alert"]').text()).toContain('Type what you’re looking for')
    expect(searchBox(wrapper).attributes('aria-invalid')).toBe('true')
  })

  it('shows only the newest search when an older answer arrives late', async () => {
    const slow = deferredReply()
    const fast = deferredReply()
    const { requests } = stubWorkspace({
      'GET /api/search': (request) => (queryOf(request).q === 'moss' ? slow.reply : fast.reply),
    })
    const { wrapper } = await mountAppAt('/')
    await flushPromises()

    await searchFor(wrapper, 'moss')
    await searchFor(wrapper, 'lichen')
    const [firstRequest, secondRequest] = requestsTo(requests, '/api/search')
    expect(firstRequest!.signal?.aborted).toBe(true)
    expect(secondRequest!.signal?.aborted).toBe(false)

    fast.release({ status: 200, json: [searchHit({ title: 'Lichen survey' })] })
    await flushPromises()
    expect(resultHeadings(wrapper)).toEqual(['Lichen survey'])

    slow.release({
      status: 200,
      json: [searchHit({ title: 'Moss atlas' })],
      ignoreAbort: true,
    })
    await flushPromises()

    expect(wrapper.get('main h2').text()).toBe('Results for “lichen”')
    expect(resultHeadings(wrapper)).toEqual(['Lichen survey'])
    expect(requestsTo(requests, '/api/search')).toHaveLength(2)
  })

  it('pastes an image to search by it and links each hit to its source page', async () => {
    const fromCapturedPage = imageSearchHit({
      title: 'Lighthouse photo',
      matchKind: 'Exact',
      hammingDistance: 0,
      cosineSimilarity: 1,
      sourcePageId: essay.id,
      sourcePageUrl: 'https://coast.test/lighthouses',
    })
    const fromUncapturedPage = imageSearchHit({
      title: 'Harbor sketch',
      sourcePageUrl: 'https://sketches.test/harbor?ref=1',
    })
    const ownPage = imageSearchHit({ kind: 'Webpage', title: 'Coastal walks' })
    const withOwnSource = {
      ...ownPage,
      sourcePageId: ownPage.id,
      sourcePageUrl: 'https://walks.test/',
    }
    const { requests } = stubWorkspace({
      'POST /api/search/image': {
        status: 200,
        json: [fromCapturedPage, fromUncapturedPage, withOwnSource],
      },
    })
    const { wrapper } = await mountAppAt('/?media=Images')
    await flushPromises()

    const image = pngFile()
    const event = await pasteFiles(wrapper, [image])

    expect(event.defaultPrevented).toBe(true)
    const [upload] = requestsTo(requests, '/api/search/image')
    expect(upload!.method).toBe('POST')
    expect(upload!.headers.get('Content-Type')).toBe('image/png')
    expect(upload!.rawBody).toBe(image)
    expect(queryOf(upload!)).toEqual({ tier: 'All', media: 'Images' })

    expect(wrapper.get('main h2').text()).toBe('Matches for your image')
    expect(wrapper.get('img[alt="Your search image"]').attributes('src')).toBe(
      objectUrls.created[0],
    )
    expect(resultHeadings(wrapper)).toEqual(['Lighthouse photo', 'Harbor sketch', 'Coastal walks'])
    const results = wrapper.get('ul[aria-label="Search results"]').findAll('li')
    expect(results[0]!.text()).toContain('Exact match')
    expect(results[1]!.text()).toContain('Visually similar · 82%')

    // A captured source page opens inside Violet; an uncaptured one opens on the web.
    const internal = linkStartingWith(results[0]!, 'Source page')
    expect(internal.attributes('href')).toBe(`/items/${essay.id}`)
    expect(internal.text()).toContain('coast.test')
    const external = linkStartingWith(results[1]!, 'Source page')
    expect(external.attributes('href')).toBe('https://sketches.test/harbor?ref=1')
    expect(external.attributes('target')).toBe('_blank')
    expect(external.attributes('rel')).toBe('noopener noreferrer')
    expect(results[2]!.text()).not.toContain('Source page')

    await buttonNamed(wrapper, 'Clear Search').trigger('click')
    await flushPromises()
    expect(objectUrls.revoked).toContain(objectUrls.created[0])
  })

  it('searches by a dropped image and explains why a dropped link is not searched', async () => {
    const { requests } = stubWorkspace({
      'POST /api/search/image': { status: 200, json: [imageSearchHit({ title: 'Dune study' })] },
    })
    const { wrapper } = await mountAppAt('/')
    await flushPromises()

    await dropOnSearchBar(wrapper, [], ['text/uri-list'])
    expect(requestsTo(requests, '/api/search/image')).toHaveLength(0)
    expect(wrapper.get('[role="alert"]').text()).toContain('can’t search a dropped link')

    const image = pngFile('dune.png')
    await dropOnSearchBar(wrapper, [image], [])
    expect(requestsTo(requests, '/api/search/image')[0]!.rawBody).toBe(image)
    expect(resultHeadings(wrapper)).toEqual(['Dune study'])
    expect(wrapper.find('form [role="alert"]').exists()).toBe(false)
  })

  it('checks a chosen image before it leaves the browser', async () => {
    const { requests } = stubWorkspace({
      'POST /api/search/image': { status: 200, json: [] },
    })
    const { wrapper } = await mountAppAt('/')
    await flushPromises()
    expect(buttonNamed(wrapper, 'Search by Image').attributes('type')).toBe('button')

    await chooseFiles(wrapper, [new File(['<svg/>'], 'vector.svg', { type: 'image/svg+xml' })])
    expect(wrapper.get('[role="alert"]').text()).toBe('Use a JPEG, PNG, WebP or GIF image.')

    const oversized = new File([new Uint8Array(8 * 1024 * 1024 + 1)], 'huge.png', {
      type: 'image/png',
    })
    await chooseFiles(wrapper, [oversized])
    expect(wrapper.get('[role="alert"]').text()).toContain('larger than 8 MB')

    await chooseFiles(wrapper, [pngFile(), pngFile('second.png')])
    expect(wrapper.get('[role="alert"]').text()).toBe('Use one image at a time.')
    expect(requestsTo(requests, '/api/search/image')).toHaveLength(0)

    await chooseFiles(wrapper, [pngFile()])
    expect(requestsTo(requests, '/api/search/image')).toHaveLength(1)
    expect(wrapper.text()).toContain('No matches')
  })

  it('finds images similar to a library item and follows the tier and media filters', async () => {
    const lookalike = imageSearchHit({ title: 'Harbor at dawn', tier: 'Vault' })
    const { requests } = stubWorkspace({
      [`GET /api/items/${harbor.id}/similar`]: { status: 200, json: [lookalike] },
      [`GET /api/items/${lookalike.id}/similar`]: { status: 200, json: [] },
    })
    const { wrapper } = await mountAppAt('/')
    await flushPromises()

    await buttonNamed(wrapper, 'Find Similar').trigger('click')
    await vi.waitFor(() =>
      expect(wrapper.find('ul[aria-label="Search results"]').exists()).toBe(true),
    )

    const similar = requestsTo(requests, `/api/items/${harbor.id}/similar`)
    expect(queryOf(similar[0]!)).toEqual({
      tier: 'All',
      media: 'Everything',
      assetId: harbor.preview!.assetId,
    })
    expect(wrapper.get('main h2').text()).toBe('Similar to Harbor at dusk')
    await vi.waitFor(() => expect(document.activeElement).toBe(wrapper.get('main h2').element))
    expect(resultHeadings(wrapper)).toEqual(['Harbor at dawn'])

    await buttonNamed(wrapper, 'Vault').trigger('click')
    await flushPromises()
    expect(queryOf(requestsTo(requests, `/api/items/${harbor.id}/similar`).at(-1)!)).toMatchObject({
      tier: 'Vault',
      media: 'Everything',
    })
    expect(wrapper.text()).toContain('Webpages and images in Vault.')

    // A hit offers Find Similar from its own matched image.
    await buttonNamed(wrapper.get('ul[aria-label="Search results"]'), 'Find Similar').trigger(
      'click',
    )
    await flushPromises()
    expect(wrapper.get('main h2').text()).toBe('Similar to Harbor at dawn')
    expect(queryOf(requestsTo(requests, `/api/items/${lookalike.id}/similar`)[0]!)).toMatchObject({
      tier: 'Vault',
      assetId: lookalike.preview.assetId,
    })
    expect(document.activeElement).toBe(wrapper.get('main h2').element)
  })

  it('opens and promotes text hits, which stay listed under a Stream filter', async () => {
    const hit = searchHit({ title: 'New Agent', tier: 'Stream' })
    stubWorkspace({
      'GET /api/search': { status: 200, json: [hit] },
      [`PUT /api/library/items/${hit.id}/promote`]: { status: 204 },
    })
    const { wrapper } = await mountAppAt('/?tier=Stream')
    await flushPromises()
    await searchFor(wrapper, 'agent')

    const results = wrapper.get('ul[aria-label="Search results"]')
    expect(linkStartingWith(results, 'New Agent').attributes('href')).toBe(`/items/${hit.id}`)
    expect(linkStartingWith(results, 'Open Original').attributes('href')).toBe(hit.canonicalUrl)
    await buttonNamed(results, 'Promote to Vault').trigger('click')
    await flushPromises()

    expect(resultHeadings(wrapper)).toEqual(['New Agent'])
    expect(results.findAll('button')).toHaveLength(0)
    expect(results.text()).toContain('Vault')
  })

  it.each([
    { kind: 'text', headings: ['New Agent', 'Other'] },
    { kind: 'image', headings: ['Other'] },
  ])(
    'applies a promotion confirmed while a $kind search is still running',
    async ({ kind, headings }) => {
      const item = libraryItem({ title: 'New Agent', tier: 'Stream' })
      const promotion = deferredReply()
      const answer = deferredReply()
      stubWorkspace({
        'GET /api/library/items': pageReply([item]),
        [`PUT /api/library/items/${item.id}/promote`]: () => promotion.reply,
        'GET /api/search': () => answer.reply,
        'POST /api/search/image': () => answer.reply,
      })
      const { wrapper } = await mountAppAt('/?tier=Stream')
      await flushPromises()

      await buttonNamed(wrapper, 'Promote to Vault').trigger('click')
      if (kind === 'text') await searchFor(wrapper, 'agent')
      else await pasteFiles(wrapper, [pngFile()])
      promotion.release({ status: 204 })
      await flushPromises()
      // The server read these hits before the promotion, so they still say Stream.
      const { id, title } = item
      answer.release({
        status: 200,
        json: [
          imageSearchHit({ id, title, tier: 'Stream' }),
          imageSearchHit({ title: 'Other', tier: 'Vault' }),
        ],
      })
      await vi.waitFor(() => expect(resultHeadings(wrapper)).toEqual(headings))

      const results = wrapper.get('ul[aria-label="Search results"]')
      expect(
        results.findAll('button').filter((button) => button.text().startsWith('Promote')),
      ).toHaveLength(0)
      expect(results.text()).not.toContain('Stream')
    },
  )

  it('drops a promoted image hit when the results are limited to Stream', async () => {
    const [first, second] = [
      imageSearchHit({ title: 'First photo', tier: 'Stream' }),
      imageSearchHit({ title: 'Second photo', tier: 'Stream' }),
    ]
    stubWorkspace({
      'POST /api/search/image': { status: 200, json: [first, second] },
      [`PUT /api/library/items/${first.id}/promote`]: { status: 204 },
      [`PUT /api/library/items/${second.id}/promote`]: { status: 204 },
    })
    const { wrapper } = await mountAppAt('/?tier=Stream')
    await flushPromises()
    await pasteFiles(wrapper, [pngFile()])

    const promoteFirst = buttonNamed(wrapper, 'Promote to Vault for First photo')
    promoteFirst.element.focus()
    await promoteFirst.trigger('click')
    await flushPromises()

    expect(resultHeadings(wrapper)).toEqual(['Second photo'])
    expect(document.activeElement).toBe(linkStartingWith(wrapper, 'Second photo').element)

    const promoteSecond = buttonNamed(wrapper, 'Promote to Vault for Second photo')
    promoteSecond.element.focus()
    await promoteSecond.trigger('click')
    await flushPromises()

    expect(wrapper.text()).toContain('No matches')
    expect(document.activeElement).toBe(wrapper.get('main h2').element)
  })

  it('keeps text results when the filters change', async () => {
    const { requests } = stubWorkspace({ 'GET /api/search': { status: 200, json: [] } })
    const { wrapper } = await mountAppAt('/')
    await flushPromises()

    await searchFor(wrapper, 'harbor')
    await buttonNamed(wrapper, 'Stream').trigger('click')
    await flushPromises()

    expect(requestsTo(requests, '/api/search')).toHaveLength(1)
    expect(wrapper.get('main h2').text()).toBe('Results for “harbor”')
  })

  it('explains a busy image search and searches again on request', async () => {
    const { requests } = stubWorkspace({
      'POST /api/search/image': [
        { status: 429, headers: { 'Retry-After': '2' } },
        { status: 200, json: [imageSearchHit({ title: 'Second try' })] },
      ],
    })
    const { wrapper } = await mountAppAt('/')
    await flushPromises()

    await pasteFiles(wrapper, [pngFile()])
    expect(wrapper.get('[role="alert"]').text()).toContain(
      'Another image search is running. Try again in 2 seconds.',
    )

    await buttonNamed(wrapper, 'Try Again').trigger('click')
    await flushPromises()
    expect(requestsTo(requests, '/api/search/image')).toHaveLength(2)
    expect(resultHeadings(wrapper)).toEqual(['Second try'])
  })

  it('reports a search that ran out of time', async () => {
    stubWorkspace({
      'GET /api/search': () => {
        throw new DOMException('The operation timed out.', 'TimeoutError')
      },
    })
    const { wrapper } = await mountAppAt('/')
    await flushPromises()

    await searchFor(wrapper, 'slow')

    expect(wrapper.get('[role="alert"]').text()).toContain('Search took too long. Try again.')
  })

  it('returns to sign-in when the session ended during a search', async () => {
    stubWorkspace({
      'GET /api/auth/session': [sessionActive, sessionMissing],
      'GET /api/search': { status: 401 },
    })
    const { wrapper, router } = await mountAppAt('/')
    await flushPromises()

    await searchFor(wrapper, 'harbor')

    await vi.waitFor(() => expect(router.currentRoute.value.name).toBe('login'))
  })

  it('opens a source page and shows the same search again on the way back', async () => {
    const hit = imageSearchHit({ title: 'Lighthouse photo', sourcePageId: essay.id })
    const { requests } = stubWorkspace({
      'GET /api/search': { status: 200, json: [hit] },
      [`GET /api/library/items/${essay.id}`]: {
        status: 200,
        json: detailOf({ ...essay, excerpt: 'Notes taken on the north shore.' }),
      },
    })
    const { wrapper, router } = await mountAppAt('/?layout=editorial')
    await flushPromises()
    await searchFor(wrapper, 'lighthouse')

    await linkStartingWith(wrapper, 'Source page').trigger('click')
    await vi.waitFor(() => expect(router.currentRoute.value.name).toBe('item'))
    await flushPromises()
    expect(wrapper.get('h1').text()).toBe('On field notes')
    expect(wrapper.text()).toContain('Notes taken on the north shore.')

    await linkStartingWith(wrapper, 'Back to Library').trigger('click')
    await vi.waitFor(() => expect(router.currentRoute.value.name).toBe('home'))
    await flushPromises()
    expect(router.currentRoute.value.query).toEqual({ layout: 'editorial' })
    expect(wrapper.get('main h2').text()).toBe('Results for “lighthouse”')
    expect(searchBox(wrapper).element.value).toBe('lighthouse')
    expect(requestsTo(requests, '/api/search')).toHaveLength(2)
  })
})
