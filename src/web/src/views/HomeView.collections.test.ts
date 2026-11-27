import { DOMWrapper, flushPromises } from '@vue/test-utils'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { mountAppAt, sessionActive, stubAuthApi, stubSecureContext } from '@/test/authApp'
import type { StubReply, StubRoutes } from '@/test/authApp'
import {
  buttonNamed,
  facetsReply,
  libraryItem,
  linkStartingWith,
  openDialog,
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
const moodboard = { id: '33333333-3333-4333-8333-333333333333', name: 'Moodboard', itemCount: 0 }
const collectionsPath = '/api/library/collections'

/** Stubs the session, items, and a sequence of facet replies, and returns the recorded requests. */
function stubLibrary(facets: StubReply[], extra: StubRoutes = {}) {
  return stubAuthApi({
    'GET /api/auth/session': sessionActive,
    'GET /api/library/facets': facets,
    'GET /api/library/items': pageReply([libraryItem({ title: 'Field notes' })]),
    ...extra,
  })
}

/** The sidebar's navigation landmark. */
function sidebarText() {
  return document.querySelector('nav[aria-label="Collections and tags"]')?.textContent ?? ''
}

/** Opens a collection's action menu from the keyboard and picks one command. */
async function chooseMenuCommand(collectionName: string, command: string) {
  const trigger = document.body.querySelector(`button[aria-label="Actions for ${collectionName}"]`)
  if (trigger === null) throw new Error(`No actions for ${collectionName}`)
  await new DOMWrapper(trigger).trigger('keydown', { key: 'Enter' })
  await flushPromises()
  const item = [...document.body.querySelectorAll('[role="menuitem"]')].find((candidate) =>
    candidate.textContent?.includes(command),
  )
  if (item === undefined) throw new Error(`No menu command ${command}`)
  await new DOMWrapper(item).trigger('click')
  await flushPromises()
}

describe('HomeView collections', () => {
  beforeEach(() => {
    stubSecureContext()
    stubEventSource()
  })
  afterEach(() => {
    vi.unstubAllGlobals()
    document.body.innerHTML = ''
  })

  it('creates a collection from the sidebar with a trimmed name', async () => {
    const { requests } = stubLibrary([facetsReply(), facetsReply({ collections: [moodboard] })], {
      [`POST ${collectionsPath}`]: { status: 201, json: moodboard },
    })
    const { wrapper } = await mountAppAt('/')
    await flushPromises()
    expect(sidebarText()).toContain('No collections yet.')

    await wrapper.get('button[aria-label="New collection"]').trigger('click')
    await flushPromises()
    const dialog = openDialog()
    expect(dialog.text()).toContain('New collection')

    await dialog.get('form').trigger('submit')
    expect(dialog.get('[role="alert"]').text()).toBe('Enter a collection name.')
    expect(requestsTo(requests, 'POST', collectionsPath)).toHaveLength(0)

    await dialog.get('input[name="collection-name"]').setValue('  Moodboard ')
    await dialog.get('form').trigger('submit')
    await flushPromises()

    expect(requestsTo(requests, 'POST', collectionsPath)[0]!.body).toEqual({ name: 'Moodboard' })
    await vi.waitFor(() => expect(document.body.querySelector('[role="dialog"]')).toBeNull())
    expect(requestsTo(requests, 'GET', '/api/library/facets')).toHaveLength(2)
    expect(linkStartingWith(wrapper, 'Moodboard').attributes('href')).toBe(
      `/?collection=${moodboard.id}`,
    )
    expect(wrapper.get('nav [role="status"]').text()).toBe('Created collection Moodboard.')
  })

  it('explains a rejected name and keeps the dialog open', async () => {
    stubLibrary([facetsReply()], { [`POST ${collectionsPath}`]: { status: 400 } })
    const { wrapper } = await mountAppAt('/')
    await flushPromises()

    await wrapper.get('button[aria-label="New collection"]').trigger('click')
    await flushPromises()
    await openDialog().get('input[name="collection-name"]').setValue('Too long')
    await openDialog().get('form').trigger('submit')
    await flushPromises()

    expect(openDialog().get('[role="alert"]').text()).toBe('Use a name of 1 to 256 characters.')
  })

  it('renames a collection from its menu', async () => {
    const renamed = { ...readingList, name: 'Weekend reading' }
    const { requests } = stubLibrary(
      [facetsReply({ collections: [readingList] }), facetsReply({ collections: [renamed] })],
      { [`PUT ${collectionsPath}/${readingList.id}`]: { status: 204 } },
    )
    const { wrapper } = await mountAppAt('/')
    await flushPromises()

    await chooseMenuCommand('Reading list', 'Rename')
    const input = openDialog().get('input[name="collection-name"]')
    expect((input.element as HTMLInputElement).value).toBe('Reading list')
    await input.setValue('Weekend reading')
    await openDialog().get('form').trigger('submit')
    await flushPromises()

    expect(requestsTo(requests, 'PUT', `${collectionsPath}/${readingList.id}`)[0]!.body).toEqual({
      name: 'Weekend reading',
    })
    expect(sidebarText()).toContain('Weekend reading')
    expect(sidebarText()).not.toContain('Reading list')
    expect(wrapper.get('nav [role="status"]').text()).toBe('Renamed collection to Weekend reading.')
  })

  it('deletes a collection only after confirmation and leaves its filter', async () => {
    const { requests } = stubLibrary([facetsReply({ collections: [readingList] }), facetsReply()], {
      [`DELETE ${collectionsPath}/${readingList.id}`]: { status: 204 },
    })
    const { wrapper, router } = await mountAppAt(`/?tier=Vault&collection=${readingList.id}`)
    await flushPromises()
    expect(wrapper.get('h1').text()).toBe('Reading list')

    await chooseMenuCommand('Reading list', 'Delete')
    expect(openDialog('alertdialog').text()).toContain('Delete Reading list?')
    await buttonNamed(openDialog('alertdialog'), 'Keep Collection', { exact: true }).trigger(
      'click',
    )
    await flushPromises()
    expect(requestsTo(requests, 'DELETE', `${collectionsPath}/${readingList.id}`)).toHaveLength(0)

    await chooseMenuCommand('Reading list', 'Delete')
    await buttonNamed(openDialog('alertdialog'), 'Delete Collection', { exact: true }).trigger(
      'click',
    )
    await flushPromises()

    expect(requestsTo(requests, 'DELETE', `${collectionsPath}/${readingList.id}`)).toHaveLength(1)
    expect(router.currentRoute.value.query).toEqual({ tier: 'Vault' })
    const itemRequests = requestsTo(requests, 'GET', '/api/library/items')
    expect(queryOf(itemRequests.at(-1)!)).toEqual({
      tier: 'Vault',
      media: 'Everything',
      limit: '40',
    })
    expect(sidebarText()).toContain('No collections yet.')
    expect(wrapper.get('nav [role="status"]').text()).toBe(
      'Deleted collection Reading list. Its items are still in the library.',
    )
    await vi.waitFor(() => expect(document.activeElement?.textContent?.trim()).toBe('Collections'))
  })
})
