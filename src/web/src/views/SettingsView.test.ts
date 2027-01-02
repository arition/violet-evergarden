import { flushPromises } from '@vue/test-utils'
import type { VueWrapper } from '@vue/test-utils'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { PairedDevice } from '@/lib/settingsApi'
import { mountAppAt, sessionActive, sessionMissing, stubSecureContext } from '@/test/authApp'
import { buttonNamed, openDialog, requestsTo } from '@/test/libraryApp'
import {
  controlLabelled,
  dialogButton,
  providerPath,
  providerView,
  sectionNamed,
  stubSettings,
} from '@/test/settingsApp'

const hostedBase = 'https://models.example.test/v1/'
const localBase = 'http://localhost:11434/v1/'

const laptop: PairedDevice = {
  id: 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa',
  name: 'Firefox on laptop',
  scopes: ['capture'],
  createdAt: '2026-03-01T12:00:00Z',
  revokedAt: null,
}
const desktop: PairedDevice = {
  id: 'bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb',
  name: 'Chromium on desktop',
  scopes: ['capture'],
  createdAt: '2026-02-01T12:00:00Z',
  revokedAt: null,
}

/** Submits the form inside a named settings section and flushes pending updates. */
async function submitSectionForm(wrapper: VueWrapper, heading: string) {
  await sectionNamed(wrapper, heading).get('form').trigger('submit')
  await flushPromises()
}

describe('SettingsView', () => {
  beforeEach(() => stubSecureContext())
  afterEach(() => {
    vi.unstubAllGlobals()
    document.body.innerHTML = ''
  })

  it('saves capture settings and shows the stored values when the page opens again', async () => {
    const stored = { streamTtlDays: 7, visualSnapshotsEnabled: true }
    const { requests } = stubSettings({
      'GET /api/settings': [
        { status: 200, json: { streamTtlDays: 30, visualSnapshotsEnabled: false } },
        { status: 200, json: stored },
      ],
      'PUT /api/settings': { status: 200, json: stored },
    })
    const { wrapper } = await mountAppAt('/settings')
    await flushPromises()

    expect(document.title).toBe('Settings · Violet Evergarden')
    const days = controlLabelled(wrapper, 'Keep Stream captures for (days)')
    const screenshots = controlLabelled(wrapper, 'Save a full-page screenshot with Vault pages')
    expect(days.element.value).toBe('30')
    expect(screenshots.attributes('aria-checked')).toBe('false')

    await days.setValue('7')
    await screenshots.trigger('click')
    await submitSectionForm(wrapper, 'Capture')

    expect(requestsTo(requests, 'PUT', '/api/settings').map((request) => request.body)).toEqual([
      stored,
    ])
    expect(wrapper.text()).toContain('Capture settings saved.')
    wrapper.unmount()
    document.body.innerHTML = ''

    const reopened = await mountAppAt('/settings')
    await flushPromises()
    const reopenedDays = controlLabelled(reopened.wrapper, 'Keep Stream captures for (days)')
    expect(reopenedDays.element.value).toBe('7')
    expect(
      controlLabelled(reopened.wrapper, 'Save a full-page screenshot with Vault pages').attributes(
        'aria-checked',
      ),
    ).toBe('true')
  })

  it('refuses a retention outside 1 to 3,650 days without sending it', async () => {
    const { requests } = stubSettings({})
    const { wrapper } = await mountAppAt('/settings')
    await flushPromises()

    const days = controlLabelled(wrapper, 'Keep Stream captures for (days)')
    await days.setValue('0')
    await submitSectionForm(wrapper, 'Capture')

    expect(wrapper.text()).toContain('Enter a whole number of days from 1 to 3,650.')
    expect(days.attributes('aria-invalid')).toBe('true')
    expect(document.activeElement).toBe(days.element)
    expect(requestsTo(requests, 'PUT', '/api/settings')).toEqual([])
  })

  it('revokes one paired device after confirmation and keeps the others', async () => {
    const revokedLaptop = { ...laptop, revokedAt: '2026-03-02T09:00:00Z' }
    const { requests } = stubSettings({
      'GET /api/auth/devices': [
        { status: 200, json: [laptop, desktop] },
        { status: 200, json: [revokedLaptop, desktop] },
      ],
      [`POST /api/auth/devices/${laptop.id}/revoke`]: { status: 204 },
    })
    const { wrapper } = await mountAppAt('/settings')
    await flushPromises()
    expect(wrapper.text()).toContain('2 of 2 devices are active.')

    await buttonNamed(wrapper, `Revoke ${laptop.name}`, { exact: true }).trigger('click')
    await flushPromises()
    expect(openDialog('alertdialog').text()).toContain(`Revoke ${laptop.name}?`)
    await dialogButton('Keep Device').trigger('click')
    await flushPromises()
    expect(requests.some((request) => request.path.endsWith('/revoke'))).toBe(false)

    await buttonNamed(wrapper, `Revoke ${laptop.name}`, { exact: true }).trigger('click')
    await flushPromises()
    await dialogButton('Revoke Device').trigger('click')
    await vi.waitFor(() => expect(wrapper.text()).toContain('1 of 2 devices are active.'))

    const revocations = requests.filter((request) => request.path.endsWith('/revoke'))
    expect(revocations.map((request) => request.path)).toEqual([
      `/api/auth/devices/${laptop.id}/revoke`,
    ])
    expect(revocations[0]!.body).toBeUndefined()
    expect(wrapper.text()).toContain(`${laptop.name} was revoked. It can no longer save captures.`)
    const rows = sectionNamed(wrapper, 'Paired devices').findAll('li')
    expect(rows[0]!.text()).toContain('Revoked')
    expect(rows[0]!.findAll('button')).toHaveLength(0)
    expect(rows[1]!.text()).toContain('Active')
    expect(buttonNamed(rows[1]!, `Revoke ${desktop.name}`, { exact: true }).exists()).toBe(true)
  })

  it('returns to sign-in when the session has ended during a revocation', async () => {
    stubSettings({
      'GET /api/auth/session': [sessionActive, sessionMissing],
      'GET /api/auth/devices': { status: 200, json: [laptop] },
      [`POST /api/auth/devices/${laptop.id}/revoke`]: { status: 401 },
    })
    const { wrapper, router } = await mountAppAt('/settings')
    await flushPromises()

    await buttonNamed(wrapper, `Revoke ${laptop.name}`, { exact: true }).trigger('click')
    await flushPromises()
    await dialogButton('Revoke Device').trigger('click')
    await vi.waitFor(() => expect(router.currentRoute.value.name).toBe('login'))
    expect(router.currentRoute.value.query).toEqual({ next: '/settings' })
  })

  it('saves a free-form embedding endpoint and never shows the key again', async () => {
    const saved = providerView({
      management: 'Owner',
      status: 'Active',
      revision: 3,
      canStoreApiKeys: true,
      embeddings: {
        baseUrl: hostedBase,
        model: 'embed-small',
        dimensions: 768,
        sendDimensions: false,
        hasApiKey: true,
      },
      sendsSearchQueries: true,
    })
    const { requests } = stubSettings({
      [`GET ${providerPath}`]: {
        status: 200,
        json: providerView({ management: 'Owner', canStoreApiKeys: true }),
      },
      [`PUT ${providerPath}`]: { status: 200, json: saved },
    })
    const { wrapper } = await mountAppAt('/settings')
    await flushPromises()

    await controlLabelled(wrapper, 'Use a provider for text embeddings').trigger('click')
    await flushPromises()
    expect(
      controlLabelled(wrapper, 'Use this provider for search queries').attributes('aria-checked'),
    ).toBe('true')
    await controlLabelled(wrapper, 'Endpoint').setValue(' https://Models.Example.test/v1 ')
    await controlLabelled(wrapper, 'Model name').setValue('embed-small')
    await controlLabelled(wrapper, 'Dimensions').setValue('768')
    await controlLabelled(wrapper, 'Enter a key').trigger('click')
    await flushPromises()
    await controlLabelled(wrapper, 'New API key').setValue('sk-synthetic-fixture')
    expect(wrapper.get('button[aria-label="Show API key"]').attributes('aria-pressed')).toBe(
      'false',
    )
    await submitSectionForm(wrapper, 'AI enrichment')

    expect(requestsTo(requests, 'PUT', providerPath).map((request) => request.body)).toEqual([
      {
        vision: null,
        embeddings: {
          baseUrl: 'https://Models.Example.test/v1',
          model: 'embed-small',
          apiKeyAction: 'replace',
          apiKey: 'sk-synthetic-fixture',
          dimensions: 768,
          sendDimensions: false,
        },
        sendsSearchQueries: true,
      },
    ])
    expect(wrapper.text()).toContain('AI provider settings saved.')
    expect(wrapper.text()).toContain('Running')
    expect(wrapper.html()).not.toContain('sk-synthetic-fixture')
    expect(controlLabelled(wrapper, 'Endpoint').element.value).toBe(hostedBase)
    const keep = controlLabelled(wrapper, 'Keep the saved key')
    expect(keep.attributes('aria-checked')).toBe('true')

    // The same endpoint written differently keeps the saved key.
    await controlLabelled(wrapper, 'Endpoint').setValue('https://MODELS.example.test:443/v1')
    await flushPromises()
    expect(controlLabelled(wrapper, 'Keep the saved key').attributes('aria-checked')).toBe('true')
    expect(wrapper.text()).not.toContain('The saved key belongs to the previous endpoint.')

    // A saved key never follows a new endpoint, and an HTTP endpoint can take a new key.
    await controlLabelled(wrapper, 'Endpoint').setValue(localBase)
    await flushPromises()
    expect(wrapper.text()).toContain('The saved key belongs to the previous endpoint.')
    expect(controlLabelled(wrapper, 'Remove the key').attributes('aria-checked')).toBe('true')
    await controlLabelled(wrapper, 'Enter a new key').trigger('click')
    await flushPromises()
    const newKey = controlLabelled(wrapper, 'New API key')
    await newKey.setValue('lan-proxy-token')
    expect(newKey.element.value).toBe('lan-proxy-token')
  })

  it('sends a new key to an HTTP endpoint', async () => {
    const { requests } = stubSettings({
      [`GET ${providerPath}`]: {
        status: 200,
        json: providerView({ management: 'Owner', canStoreApiKeys: true }),
      },
      [`PUT ${providerPath}`]: { status: 200, json: providerView({ management: 'Owner' }) },
    })
    const { wrapper } = await mountAppAt('/settings')
    await flushPromises()

    await controlLabelled(wrapper, 'Use a provider for image descriptions').trigger('click')
    await flushPromises()
    await controlLabelled(wrapper, 'Endpoint').setValue(localBase)
    await controlLabelled(wrapper, 'Model name').setValue('vision-small')
    await controlLabelled(wrapper, 'Enter a key').trigger('click')
    await flushPromises()
    await controlLabelled(wrapper, 'New API key').setValue('local-proxy-token')
    await submitSectionForm(wrapper, 'AI enrichment')

    expect(requestsTo(requests, 'PUT', providerPath).map((request) => request.body)).toEqual([
      {
        vision: {
          baseUrl: localBase,
          model: 'vision-small',
          apiKeyAction: 'replace',
          apiKey: 'local-proxy-token',
        },
        embeddings: null,
        sendsSearchQueries: false,
      },
    ])
  })

  it('checks provider fields before saving', async () => {
    const { requests } = stubSettings({
      [`GET ${providerPath}`]: {
        status: 200,
        json: providerView({ management: 'Owner' }),
      },
    })
    const { wrapper } = await mountAppAt('/settings')
    await flushPromises()

    await controlLabelled(wrapper, 'Use a provider for text embeddings').trigger('click')
    await flushPromises()
    await controlLabelled(wrapper, 'Dimensions').setValue('5000')
    await submitSectionForm(wrapper, 'AI enrichment')

    const endpoint = controlLabelled(wrapper, 'Endpoint')
    expect(wrapper.text()).toContain('Enter the API base URL, such as https://api.openai.com/v1.')
    expect(wrapper.text()).toContain('Enter the model name the provider expects.')
    expect(wrapper.text()).toContain('Enter a whole number from 1 to 4,096.')
    expect(endpoint.attributes('aria-invalid')).toBe('true')
    expect(document.activeElement).toBe(endpoint.element)
    expect(requestsTo(requests, 'PUT', providerPath)).toEqual([])
    expect(controlLabelled(wrapper, 'Enter a key').attributes('disabled')).toBeDefined()
  })

  it.each([
    ['ftp://models.example.test/v1', 'Enter a full address that starts with https:// or http://.'],
    ['https:/models.example.test/v1', 'Enter a full address that starts with https:// or http://.'],
    ['models.example.test/v1', 'Enter a full address that starts with https:// or http://.'],
    ['https://user:secret@models.example.test/v1', 'Remove the user name or password'],
    ['https://@models.example.test/v1', 'Remove the user name or password'],
    ['https://models.example.test/v1?key=1', 'Remove the query (?…) and fragment (#…)'],
    ['https://models.example.test/v1#top', 'Remove the query (?…) and fragment (#…)'],
    ['https://models.example.test/my v1', 'Remove spaces and backslashes'],
    ['https://models.example.test\\v1', 'Remove spaces and backslashes'],
    [`https://models.example.test/${'a'.repeat(2048)}`, 'at most 2,048 characters'],
  ])('refuses the endpoint %s without sending it', async (url, message) => {
    const { requests } = stubSettings({
      [`GET ${providerPath}`]: { status: 200, json: providerView({ management: 'Owner' }) },
    })
    const { wrapper } = await mountAppAt('/settings')
    await flushPromises()

    await controlLabelled(wrapper, 'Use a provider for image descriptions').trigger('click')
    await flushPromises()
    const endpoint = controlLabelled(wrapper, 'Endpoint')
    await endpoint.setValue(url)
    await controlLabelled(wrapper, 'Model name').setValue('vision-small')
    await submitSectionForm(wrapper, 'AI enrichment')

    expect(wrapper.text()).toContain(message)
    expect(document.activeElement).toBe(endpoint.element)
    expect(requestsTo(requests, 'PUT', providerPath)).toEqual([])
  })

  it('turns search queries off for a saved embedding provider', async () => {
    const stored = providerView({
      management: 'Owner',
      status: 'Active',
      revision: 5,
      embeddings: {
        baseUrl: hostedBase,
        model: 'embed-small',
        dimensions: 768,
        sendDimensions: true,
        hasApiKey: false,
      },
      sendsSearchQueries: true,
    })
    const { requests } = stubSettings({
      [`GET ${providerPath}`]: { status: 200, json: stored },
      [`PUT ${providerPath}`]: {
        status: 200,
        json: { ...stored, revision: 6, sendsSearchQueries: false },
      },
    })
    const { wrapper } = await mountAppAt('/settings')
    await flushPromises()

    const toggle = controlLabelled(wrapper, 'Use this provider for search queries')
    expect(toggle.attributes('aria-checked')).toBe('true')
    await toggle.trigger('click')
    await submitSectionForm(wrapper, 'AI enrichment')

    expect(requestsTo(requests, 'PUT', providerPath).map((request) => request.body)).toEqual([
      {
        vision: null,
        embeddings: {
          baseUrl: hostedBase,
          model: 'embed-small',
          apiKeyAction: 'clear',
          dimensions: 768,
          sendDimensions: true,
        },
        sendsSearchQueries: false,
      },
    ])
    expect(
      controlLabelled(wrapper, 'Use this provider for search queries').attributes('aria-checked'),
    ).toBe('false')
  })

  it('stops sending search queries when text embeddings are turned off', async () => {
    const { requests } = stubSettings({
      [`GET ${providerPath}`]: {
        status: 200,
        json: providerView({
          management: 'Owner',
          status: 'Active',
          revision: 2,
          embeddings: {
            baseUrl: hostedBase,
            model: 'embed-small',
            dimensions: 768,
            sendDimensions: false,
            hasApiKey: false,
          },
          sendsSearchQueries: true,
        }),
      },
      [`PUT ${providerPath}`]: {
        status: 200,
        json: providerView({ management: 'Owner', revision: 3 }),
      },
    })
    const { wrapper } = await mountAppAt('/settings')
    await flushPromises()

    await controlLabelled(wrapper, 'Use a provider for text embeddings').trigger('click')
    await submitSectionForm(wrapper, 'AI enrichment')

    expect(requestsTo(requests, 'PUT', providerPath).map((request) => request.body)).toEqual([
      { vision: null, embeddings: null, sendsSearchQueries: false },
    ])
    expect(wrapper.text()).toContain('Your search words are never sent to a provider.')
  })

  it('shows deployment providers read-only and schedules a re-index', async () => {
    const { requests } = stubSettings({
      [`GET ${providerPath}`]: {
        status: 200,
        json: providerView({
          status: 'Active',
          revision: 4,
          embeddings: {
            baseUrl: 'https://models.example.test',
            model: 'embed-large',
            dimensions: 1024,
            sendDimensions: true,
            hasApiKey: true,
          },
        }),
      },
      'POST /api/auth/deep-enrichment/rebuild': { status: 202 },
    })
    const { wrapper } = await mountAppAt('/settings')
    await flushPromises()

    expect(wrapper.text()).toContain('embed-large at https://models.example.test')
    expect(wrapper.text()).toContain('Your search words are never sent to a provider.')
    expect(wrapper.findAll('button').some((button) => button.text() === 'Save AI Providers')).toBe(
      false,
    )
    await buttonNamed(wrapper, 'Re-index Text Embeddings').trigger('click')
    await flushPromises()

    expect(requestsTo(requests, 'POST', '/api/auth/deep-enrichment/rebuild')).toHaveLength(1)
    expect(wrapper.text()).toContain('Re-indexing is scheduled.')
  })
})
