import { flushPromises } from '@vue/test-utils'
import type { VueWrapper } from '@vue/test-utils'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { mountAppAt, sessionActive, stubAuthApi, stubSecureContext } from '@/test/authApp'
import type { RecordedRequest, StubRoutes } from '@/test/authApp'
import {
  buttonNamed,
  cardHeadings,
  deferredReply,
  FakeEventSource,
  facetsReply,
  libraryItem,
  linkStartingWith,
  pageReply,
  queryOf,
  requestsTo,
  stubEventSource,
} from '@/test/libraryApp'

const readingList = {
  id: '11111111-1111-4111-8111-111111111111',
  name: 'Reading list',
  itemCount: 2,
}
const lichenTag = { id: '22222222-2222-4222-8222-222222222222', name: 'lichen', itemCount: 1 }

/** Stubs the session check, facets and an items responder, and returns the recorded requests. */
function stubLibrary(items: StubRoutes[string], extra: StubRoutes = {}) {
  return stubAuthApi({
    'GET /api/auth/session': sessionActive,
    'GET /api/library/facets': facetsReply({ collections: [readingList], tags: [lichenTag] }),
    'GET /api/library/items': items,
    ...extra,
  })
}

function itemRequests(requests: RecordedRequest[]) {
  return requests.filter((request) => request.path === '/api/library/items')
}

function button(wrapper: VueWrapper, name: string) {
  return buttonNamed(wrapper, name, { exact: true })
}

describe('HomeView', () => {
  beforeEach(() => {
    stubSecureContext()
    stubEventSource()
  })
  afterEach(() => {
    vi.unstubAllGlobals()
    document.body.innerHTML = ''
  })

  it('shows the newest items as a gallery with account links and the sidebar', async () => {
    const image = libraryItem({
      kind: 'Image',
      tier: 'Stream',
      title: 'Harbor at dusk',
      isFavorite: true,
      expiresAt: '2026-04-01T12:00:00Z',
      preview: {
        assetId: 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa',
        width: 640,
        height: 480,
        hasThumbnail: true,
      },
    })
    const page = libraryItem({ title: 'Field notes', excerpt: 'Moss grows on the north side.' })
    const { requests } = stubLibrary(pageReply([image, page]))

    const { wrapper } = await mountAppAt('/')
    await flushPromises()

    expect(wrapper.get('h1').text()).toBe('Library')
    expect(wrapper.get('a[href="/security"]').text()).toBe('Sign-in security')
    expect(button(wrapper, 'Sign out').exists()).toBe(true)
    expect(queryOf(itemRequests(requests)[0]!)).toEqual({
      tier: 'All',
      media: 'Everything',
      limit: '40',
    })

    expect(cardHeadings(wrapper)).toEqual(['Harbor at dusk', 'Field notes'])
    const thumbnail = wrapper.get('img')
    expect(thumbnail.attributes('src')).toBe(
      '/api/media/aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa/thumbnail',
    )
    expect(thumbnail.attributes('alt')).toBe('Harbor at dusk')
    expect(thumbnail.attributes('width')).toBe('640')
    expect(linkStartingWith(wrapper, 'Field notes').attributes('href')).toBe(`/items/${page.id}`)
    const original = linkStartingWith(wrapper, 'Open Original of Field notes')
    expect(original.attributes('href')).toBe(page.canonicalUrl)
    expect(original.attributes('target')).toBe('_blank')
    expect(original.attributes('rel')).toBe('noopener noreferrer')
    expect(wrapper.text()).toContain('Moss grows on the north side.')

    const sidebar = wrapper.get('nav[aria-label="Collections and tags"]')
    expect(sidebar.text()).toContain('Reading list')
    expect(sidebar.text()).toContain('2 items')
    expect(sidebar.text()).toContain('lichen')
    expect(sidebar.text()).toContain('1 item')
    expect(linkStartingWith(wrapper, 'All items').attributes('aria-current')).toBe('page')
  })

  it('filters by tier and media through the address bar', async () => {
    const vaultPage = libraryItem({ title: 'Vault page' })
    const vaultImage = libraryItem({ kind: 'Image', title: 'Vault image' })
    const { requests } = stubLibrary((request) => {
      const { tier, media } = queryOf(request)
      if (tier === 'Vault' && media === 'Images') return pageReply([vaultImage])
      if (tier === 'Vault') return pageReply([vaultImage, vaultPage])
      return pageReply([libraryItem({ title: 'Stream page', tier: 'Stream' })])
    })
    const { wrapper, router } = await mountAppAt('/')
    await flushPromises()

    expect(button(wrapper, 'All').attributes('aria-pressed')).toBe('true')
    await button(wrapper, 'Vault').trigger('click')
    await flushPromises()

    expect(router.currentRoute.value.query).toEqual({ tier: 'Vault' })
    expect(button(wrapper, 'Vault').attributes('aria-pressed')).toBe('true')
    expect(cardHeadings(wrapper)).toEqual(['Vault image', 'Vault page'])

    await button(wrapper, 'Images').trigger('click')
    await flushPromises()

    expect(router.currentRoute.value.query).toEqual({ tier: 'Vault', media: 'Images' })
    expect(queryOf(itemRequests(requests).at(-1)!)).toMatchObject({
      tier: 'Vault',
      media: 'Images',
    })
    expect(cardHeadings(wrapper)).toEqual(['Vault image'])

    // Pressing the active option again keeps it selected.
    await button(wrapper, 'Images').trigger('click')
    await flushPromises()
    expect(router.currentRoute.value.query).toEqual({ tier: 'Vault', media: 'Images' })
  })

  it('opens a filtered view straight from the address bar', async () => {
    const { requests } = stubLibrary(pageReply([libraryItem({ title: 'Saved favorite' })]))
    const { wrapper } = await mountAppAt(`/?tier=Favorites&media=Webpages&tag=${lichenTag.id}`)
    await flushPromises()

    expect(queryOf(itemRequests(requests)[0]!)).toEqual({
      tier: 'Favorites',
      media: 'Webpages',
      tag: lichenTag.id,
      limit: '40',
    })
    expect(wrapper.get('h1').text()).toBe('#lichen')
    expect(button(wrapper, 'Favorites').attributes('aria-pressed')).toBe('true')
    expect(linkStartingWith(wrapper, 'lichen').attributes('aria-current')).toBe('page')
  })

  it('switches between gallery and editorial layouts without loading items again', async () => {
    const { requests } = stubLibrary(
      pageReply([libraryItem({ title: 'Essay', excerpt: 'A long walk through the archive.' })]),
    )
    const { wrapper, router } = await mountAppAt('/')
    await flushPromises()
    expect(wrapper.find('ul[aria-label="Items"]').exists()).toBe(true)

    await button(wrapper, 'Editorial').trigger('click')
    await vi.waitFor(() => expect(wrapper.find('ol[aria-label="Items"]').exists()).toBe(true))

    expect(router.currentRoute.value.query).toEqual({ layout: 'editorial' })
    expect(wrapper.find('ul[aria-label="Items"]').exists()).toBe(false)
    expect(wrapper.get('ol[aria-label="Items"]').text()).toContain(
      'A long walk through the archive.',
    )
    expect(itemRequests(requests)).toHaveLength(1)

    await button(wrapper, 'Gallery').trigger('click')
    await vi.waitFor(() => expect(wrapper.find('ul[aria-label="Items"]').exists()).toBe(true))
    expect(itemRequests(requests)).toHaveLength(1)
  })

  it('shows a collection picked from the sidebar and keeps the other filters', async () => {
    const { requests } = stubLibrary((request) =>
      queryOf(request).collection === readingList.id
        ? pageReply([libraryItem({ title: 'Collected page' })])
        : pageReply([libraryItem({ title: 'Uncollected page' })]),
    )
    const { wrapper, router } = await mountAppAt('/?tier=Vault')
    await flushPromises()

    await linkStartingWith(wrapper, 'Reading list').trigger('click')
    await flushPromises()

    expect(router.currentRoute.value.query).toEqual({ tier: 'Vault', collection: readingList.id })
    expect(queryOf(itemRequests(requests).at(-1)!)).toMatchObject({
      tier: 'Vault',
      collection: readingList.id,
    })
    expect(wrapper.get('h1').text()).toBe('Reading list')
    expect(linkStartingWith(wrapper, 'Reading list').attributes('aria-current')).toBe('page')
    expect(linkStartingWith(wrapper, 'All items').attributes('aria-current')).toBeUndefined()
    expect(cardHeadings(wrapper)).toEqual(['Collected page'])
  })

  it('loads the next page after the last item shown', async () => {
    const first = [libraryItem({ title: 'Newest' }), libraryItem({ title: 'Middle' })]
    const second = [libraryItem({ title: 'Oldest' })]
    const { requests } = stubLibrary((request) =>
      queryOf(request).cursor === 'cursor-2' ? pageReply(second) : pageReply(first, 'cursor-2'),
    )
    const { wrapper } = await mountAppAt('/')
    await flushPromises()

    await button(wrapper, 'Load More').trigger('click')
    await flushPromises()

    expect(queryOf(itemRequests(requests).at(-1)!).cursor).toBe('cursor-2')
    expect(cardHeadings(wrapper)).toEqual(['Newest', 'Middle', 'Oldest'])
    expect(wrapper.findAll('button').some((candidate) => candidate.text() === 'Load More')).toBe(
      false,
    )
    expect(wrapper.text()).toContain('You’ve reached the oldest item.')
  })

  it('adds a live arrival once, updates its preview after enrichment, and keeps loaded pages', async () => {
    const older = [libraryItem({ title: 'Older A' }), libraryItem({ title: 'Older B' })]
    const oldest = [libraryItem({ title: 'Oldest' })]
    const preview = {
      assetId: 'bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb',
      width: 800,
      height: 600,
    }
    const arrival = libraryItem({
      kind: 'Image',
      title: 'Just captured',
      capturedAt: '2027-01-01T00:00:00.1234567+00:00',
      preview: { ...preview, hasThumbnail: false },
    })
    let stage: 'initial' | 'arrived' | 'enriched' = 'initial'
    const { requests } = stubLibrary((request) => {
      const { cursor } = queryOf(request)
      if (cursor === 'after-older') return pageReply(oldest)
      if (cursor === 'after-arrival') return pageReply([older[1]!, ...oldest])
      if (stage === 'initial') return pageReply(older, 'after-older')
      // The refreshed first page holds the arrival and one older item, so its cursor stops earlier.
      const latestArrival =
        stage === 'enriched' ? { ...arrival, preview: { ...preview, hasThumbnail: true } } : arrival
      return pageReply([latestArrival, older[0]!], 'after-arrival')
    })
    const { wrapper } = await mountAppAt('/')
    await flushPromises()
    await button(wrapper, 'Load More').trigger('click')
    await flushPromises()
    expect(cardHeadings(wrapper)).toEqual(['Older A', 'Older B', 'Oldest'])

    stage = 'arrived'
    FakeEventSource.latest.open()
    FakeEventSource.latest.send('item-captured', { itemId: arrival.id })
    FakeEventSource.latest.send('deep-enrichment-completed', { itemId: arrival.id })

    await vi.waitFor(() => expect(cardHeadings(wrapper)[0]).toBe('Just captured'))
    await flushPromises()
    expect(cardHeadings(wrapper)).toEqual(['Just captured', 'Older A', 'Older B', 'Oldest'])
    // Both notices share one refresh, so only two reads start at the newest item.
    expect(itemRequests(requests).filter((request) => !queryOf(request).cursor)).toHaveLength(2)
    expect(wrapper.get('main [role="status"]').text()).toBe('1 item just arrived')
    expect(wrapper.text()).toContain('No preview yet')
    expect(wrapper.text()).toContain('You’ve reached the oldest item.')

    stage = 'enriched'
    FakeEventSource.latest.send('local-enrichment-completed', { assetId: preview.assetId })
    await vi.waitFor(() => expect(wrapper.find('img').exists()).toBe(true))
    expect(wrapper.get('img').attributes('src')).toBe(`/api/media/${preview.assetId}/thumbnail`)
  })

  it('shows live arrivals when the owner prefers reduced motion', async () => {
    vi.stubGlobal('matchMedia', (query: string) => ({
      matches: query === '(prefers-reduced-motion: reduce)',
      media: query,
      onchange: null,
      addListener: () => {},
      removeListener: () => {},
      addEventListener: () => {},
      removeEventListener: () => {},
      dispatchEvent: () => false,
    }))
    const arrival = libraryItem({ title: 'Quiet arrival' })
    stubLibrary([pageReply([]), pageReply([arrival])])
    const { wrapper } = await mountAppAt('/')
    await flushPromises()
    expect(wrapper.text()).toContain('Nothing here yet')

    FakeEventSource.latest.send('item-promoted', { itemId: arrival.id })

    await vi.waitFor(() => expect(cardHeadings(wrapper)).toEqual(['Quiet arrival']))
  })

  it('ignores an answer for a filter the owner has already left', async () => {
    const slowAll = deferredReply()
    stubLibrary((request) =>
      queryOf(request).tier === 'Stream'
        ? pageReply([libraryItem({ title: 'Stream item', tier: 'Stream' })])
        : slowAll.reply,
    )
    const { wrapper } = await mountAppAt('/')
    await flushPromises()

    await button(wrapper, 'Stream').trigger('click')
    await flushPromises()
    slowAll.release(pageReply([libraryItem({ title: 'Stale item' })]))
    await flushPromises()

    expect(cardHeadings(wrapper)).toEqual(['Stream item'])
  })

  it('offers a retry when items fail to load', async () => {
    stubLibrary([{ status: 503 }, pageReply([libraryItem({ title: 'Recovered' })])])
    const { wrapper } = await mountAppAt('/')
    await flushPromises()

    expect(wrapper.text()).toContain('Items didn’t load')
    await button(wrapper, 'Try Again').trigger('click')
    await flushPromises()

    expect(cardHeadings(wrapper)).toEqual(['Recovered'])
  })

  it('returns to sign-in when the live stream fails because the session ended', async () => {
    stubLibrary(pageReply([]), { 'GET /api/auth/session': [sessionActive, { status: 401 }] })
    const { router } = await mountAppAt('/')
    await flushPromises()

    FakeEventSource.latest.fail(true)

    await vi.waitFor(() => expect(router.currentRoute.value.name).toBe('login'))
  })

  it('reconnects the live stream when the session is still active', async () => {
    vi.useFakeTimers({ toFake: ['setTimeout', 'clearTimeout'] })
    try {
      const newest = libraryItem({ tier: 'Stream', title: 'Newest' })
      const promoted = libraryItem({ tier: 'Stream', title: 'Promoted while offline' })
      const oldest = libraryItem({ tier: 'Stream', title: 'Oldest' })
      let streamItems = [promoted, oldest]
      stubLibrary((request) =>
        queryOf(request).cursor === 'after-newest'
          ? pageReply(streamItems)
          : pageReply([newest], 'after-newest'),
      )
      const { wrapper, router } = await mountAppAt('/?tier=Stream')
      await flushPromises()
      const first = FakeEventSource.latest
      first.open()
      await button(wrapper, 'Load More').trigger('click')
      await flushPromises()
      expect(cardHeadings(wrapper)).toEqual(['Newest', 'Promoted while offline', 'Oldest'])

      first.fail(false)
      first.fail(false)
      first.fail(false)
      await flushPromises()
      expect(first.readyState).toBe(FakeEventSource.CLOSED)

      await vi.advanceTimersByTimeAsync(2_000)
      expect(FakeEventSource.instances).toHaveLength(2)
      expect(FakeEventSource.latest.url).toBe('/api/events/stream')
      expect(router.currentRoute.value.name).toBe('home')

      streamItems = [oldest]
      FakeEventSource.latest.open()
      await vi.advanceTimersByTimeAsync(1_000)
      await flushPromises()
      expect(cardHeadings(wrapper)).toEqual(['Newest', 'Oldest'])
    } finally {
      vi.useRealTimers()
    }
  })

  it('offers no original link for captured URLs that are not http(s)', async () => {
    const suspicious = libraryItem({ title: 'Suspicious', canonicalUrl: 'javascript:alert(1)' })
    stubLibrary(pageReply([suspicious]))
    const { wrapper } = await mountAppAt('/')
    await flushPromises()

    expect(cardHeadings(wrapper)).toEqual(['Suspicious'])
    expect(linkStartingWith(wrapper, 'Suspicious').attributes('href')).toBe(
      `/items/${suspicious.id}`,
    )
    expect(
      wrapper.findAll('a').some((candidate) => candidate.text().startsWith('Open Original')),
    ).toBe(false)
  })

  describe('promoting from a card', () => {
    const stream = (title: string) =>
      libraryItem({ title, tier: 'Stream', expiresAt: '2026-04-01T12:00:00Z' })
    const promotePath = (id: string) => `/api/library/items/${id}/promote`

    /** Focuses a card's promote button and clicks it, as a keyboard or pointer user would. */
    async function clickPromote(wrapper: VueWrapper, title: string) {
      const promote = buttonNamed(wrapper, `Promote to Vault for ${title}`)
      promote.element.focus()
      await promote.trigger('click')
      return promote
    }

    it.each(['gallery', 'editorial'])(
      'updates the card in place in the %s layout',
      async (layout) => {
        const item = stream('New Agent')
        const vaultItem = libraryItem({ title: 'Kept page' })
        const pending = deferredReply()
        const { requests } = stubLibrary(pageReply([item, vaultItem]), {
          [`PUT ${promotePath(item.id)}`]: () => pending.reply,
        })
        const { wrapper, router } = await mountAppAt(`/?layout=${layout}`)
        await flushPromises()
        expect(
          wrapper.findAll('button').filter((candidate) => candidate.text().startsWith('Promote')),
        ).toHaveLength(1)

        const promote = await clickPromote(wrapper, 'New Agent')
        expect(promote.text()).toContain('Promoting…')
        await promote.trigger('click')
        pending.release({ status: 204 })
        await flushPromises()

        expect(requestsTo(requests, 'PUT', promotePath(item.id))).toHaveLength(1)
        expect(router.currentRoute.value.name).toBe('home')
        const card = wrapper.get('[aria-label="Items"] li')
        expect(card.text()).toContain('Vault')
        expect(card.text()).not.toContain('Expires')
        expect(card.text()).not.toContain('Promot')
        expect(wrapper.get('main [role="status"]').text()).toBe('Moved New Agent to Vault.')
        expect(document.activeElement).toBe(linkStartingWith(wrapper, 'New Agent').element)
      },
    )

    it('drops the card from the Stream filter and moves focus to the next one', async () => {
      const [first, second] = [stream('First'), stream('Second')]
      stubLibrary(pageReply([first, second]), {
        [`PUT ${promotePath(first.id)}`]: { status: 204 },
        [`PUT ${promotePath(second.id)}`]: { status: 204 },
      })
      const { wrapper } = await mountAppAt('/?tier=Stream')
      await flushPromises()

      await clickPromote(wrapper, 'First')
      await flushPromises()
      expect(cardHeadings(wrapper)).toEqual(['Second'])
      expect(document.activeElement).toBe(linkStartingWith(wrapper, 'Second').element)

      await clickPromote(wrapper, 'Second')
      await flushPromises()
      expect(wrapper.text()).toContain('Nothing here yet')
      expect(document.activeElement).toBe(wrapper.get('h1').element)
    })

    it('ignores a list answer read before the promotion', async () => {
      const [item, older] = [stream('Promoted'), stream('Older')]
      const stale = deferredReply()
      let reads = 0
      stubLibrary(
        () => {
          reads += 1
          return reads === 2 ? stale.reply : pageReply(reads === 1 ? [item, older] : [older])
        },
        { [`PUT ${promotePath(item.id)}`]: { status: 204 } },
      )
      const { wrapper } = await mountAppAt('/?tier=Stream')
      await flushPromises()
      FakeEventSource.latest.send('item-captured', { itemId: older.id })
      await vi.waitFor(() => expect(reads).toBe(2))

      await clickPromote(wrapper, 'Promoted')
      await flushPromises()
      stale.release(pageReply([item, older]))
      await flushPromises()

      expect(cardHeadings(wrapper)).toEqual(['Older'])
    })

    it('reads older items after the last loaded Stream item is promoted', async () => {
      const [item, older] = [stream('Only loaded'), stream('Older')]
      let next = pageReply([item], 'after-item')
      stubLibrary(() => next, {
        [`PUT ${promotePath(item.id)}`]: () => {
          next = { status: 503 }
          return { status: 204 }
        },
      })
      const { wrapper } = await mountAppAt('/?tier=Stream')
      await flushPromises()

      await clickPromote(wrapper, 'Only loaded')
      await flushPromises()
      // The promoted item is gone even though the next read failed, and the owner can retry it.
      expect(cardHeadings(wrapper)).toEqual([])
      expect(wrapper.text()).not.toContain('Nothing here yet')
      next = pageReply([older])
      await button(wrapper, 'Try Again').trigger('click')
      await flushPromises()
      expect(cardHeadings(wrapper)).toEqual(['Older'])
    })

    it.each([
      { status: 404, message: 'no longer in the library' },
      { status: 503, message: '' },
    ])('explains a $status on the card and allows another try', async ({ status, message }) => {
      const [item, other] = [stream('Stubborn'), stream('Other')]
      const { requests } = stubLibrary(pageReply([item, other]), {
        [`PUT ${promotePath(item.id)}`]: [{ status }, { status: 204 }],
      })
      const { wrapper } = await mountAppAt('/?tier=Stream')
      await flushPromises()

      const promote = await clickPromote(wrapper, 'Stubborn')
      await flushPromises()
      const alerts = wrapper.findAll('[role="alert"]')
      expect(alerts).toHaveLength(1)
      expect(alerts[0]!.text()).not.toBe('')
      expect(alerts[0]!.text()).toContain(message)
      expect(promote.attributes('aria-describedby')).toBe(alerts[0]!.attributes('id'))
      expect(cardHeadings(wrapper)).toEqual(['Stubborn', 'Other'])
      expect(document.activeElement).toBe(promote.element)

      await promote.trigger('click')
      await flushPromises()
      expect(requestsTo(requests, 'PUT', promotePath(item.id))).toHaveLength(2)
      expect(cardHeadings(wrapper)).toEqual(['Other'])
      expect(wrapper.find('[role="alert"]').exists()).toBe(false)
    })

    it('returns to sign-in when the session has ended', async () => {
      const item = stream('Locked')
      stubLibrary(pageReply([item]), {
        'GET /api/auth/session': [sessionActive, { status: 401 }],
        [`PUT ${promotePath(item.id)}`]: { status: 401 },
      })
      const { wrapper, router } = await mountAppAt('/')
      await flushPromises()

      await clickPromote(wrapper, 'Locked')
      await vi.waitFor(() => expect(router.currentRoute.value.name).toBe('login'))
    })
  })

  it('opens the collections and tags panel from a button on small screens', async () => {
    stubLibrary(pageReply([]))
    const { wrapper } = await mountAppAt('/')
    await flushPromises()
    const toggle = button(wrapper, 'Collections & Tags')

    expect(toggle.attributes('aria-expanded')).toBe('false')
    expect(wrapper.find(`#${toggle.attributes('aria-controls')}`).exists()).toBe(true)
    await toggle.trigger('click')
    expect(toggle.attributes('aria-expanded')).toBe('true')
  })
})
