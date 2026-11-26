import { flushPromises } from '@vue/test-utils'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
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
  facetsReply,
  libraryItem,
  linkStartingWith,
  pageReply,
  stubEventSource,
} from '@/test/libraryApp'

const page = libraryItem({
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
})
const itemPath = `/api/library/items/${page.id}`

function stubItem(routes: StubRoutes) {
  return stubAuthApi({ 'GET /api/auth/session': sessionActive, ...routes })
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
    const second = libraryItem({ title: 'Northern lighthouses' })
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
})
