import { flushPromises } from '@vue/test-utils'
import type { VueWrapper } from '@vue/test-utils'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { PairedDevice, ProviderSettingsView } from '@/lib/settingsApi'
import {
  mountAppAt,
  sessionActive,
  sessionMissing,
  stubAuthApi,
  stubSecureContext,
} from '@/test/authApp'
import type { RecordedRequest, StubRoutes } from '@/test/authApp'
import { buttonNamed } from '@/test/libraryApp'

const providerPath = '/api/auth/deep-enrichment/settings'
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

/** Provider settings with nothing configured, managed by the deployment unless overridden. */
function providerView(overrides: Partial<ProviderSettingsView> = {}): ProviderSettingsView {
  return {
    management: 'Deployment',
    status: 'Off',
    revision: null,
    lastRebuildAt: null,
    canStoreApiKeys: false,
    allowedBaseUrls: [],
    vision: null,
    embeddings: null,
    sendsSearchQueries: false,
    ...overrides,
  }
}

/** Stubs every route the settings screen reads, letting a test replace any of them. */
function stubSettings(routes: StubRoutes) {
  return stubAuthApi({
    'GET /api/auth/session': sessionActive,
    'GET /api/settings': {
      status: 200,
      json: { streamTtlDays: 30, visualSnapshotsEnabled: false },
    },
    [`GET ${providerPath}`]: { status: 200, json: providerView() },
    'GET /api/auth/devices': { status: 200, json: [] },
    ...routes,
  })
}

/** Finds the control a visible label names. */
function controlLabelled(wrapper: VueWrapper, text: string) {
  const label = wrapper.findAll('label').find((candidate) => candidate.text().trim() === text)
  const id = label?.attributes('for')
  if (id === undefined) throw new Error(`No label named ${text}`)
  return wrapper.get<HTMLInputElement>(`[id="${id}"]`)
}

/** Finds the form inside the section with this heading. */
function sectionForm(wrapper: VueWrapper, heading: string) {
  const section = wrapper
    .findAll('section')
    .find((candidate) => candidate.find('h2').exists() && candidate.get('h2').text() === heading)
  if (section === undefined) throw new Error(`No section named ${heading}`)
  return section
}

/** Finds a button in the open dialog, which renders outside the app's root element. */
function dialogButton(name: string): HTMLButtonElement {
  const dialog = document.querySelector('[role="alertdialog"]')
  const button = Array.from(dialog?.querySelectorAll('button') ?? []).find(
    (candidate) => candidate.textContent?.trim() === name,
  )
  if (button === undefined) throw new Error(`No dialog button named ${name}`)
  return button
}

/** Requests to one path, in order. */
function requestsTo(requests: RecordedRequest[], method: string, path: string) {
  return requests.filter((request) => request.method === method && request.path === path)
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
    await sectionForm(wrapper, 'Capture').get('form').trigger('submit')
    await flushPromises()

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
    await sectionForm(wrapper, 'Capture').get('form').trigger('submit')
    await flushPromises()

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
    expect(document.querySelector('[role="alertdialog"]')?.textContent).toContain(
      `Revoke ${laptop.name}?`,
    )
    dialogButton('Keep Device').click()
    await flushPromises()
    expect(requests.some((request) => request.path.endsWith('/revoke'))).toBe(false)

    await buttonNamed(wrapper, `Revoke ${laptop.name}`, { exact: true }).trigger('click')
    await flushPromises()
    dialogButton('Revoke Device').click()
    await vi.waitFor(() => expect(wrapper.text()).toContain('1 of 2 devices are active.'))

    const revocations = requests.filter((request) => request.path.endsWith('/revoke'))
    expect(revocations.map((request) => request.path)).toEqual([
      `/api/auth/devices/${laptop.id}/revoke`,
    ])
    expect(revocations[0]!.body).toBeUndefined()
    expect(wrapper.text()).toContain(`${laptop.name} was revoked. It can no longer save captures.`)
    const rows = wrapper.findAll('li')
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
    dialogButton('Revoke Device').click()
    await vi.waitFor(() => expect(router.currentRoute.value.name).toBe('login'))
    expect(router.currentRoute.value.query).toEqual({ next: '/settings' })
  })

  it('saves an owner-managed embedding provider and never shows the key again', async () => {
    const saved = providerView({
      management: 'Owner',
      status: 'Active',
      revision: 3,
      canStoreApiKeys: true,
      allowedBaseUrls: [hostedBase, localBase],
      embeddings: {
        baseUrl: hostedBase,
        model: 'embed-small',
        dimensions: 768,
        sendDimensions: false,
        hasApiKey: true,
      },
    })
    const { requests } = stubSettings({
      [`GET ${providerPath}`]: {
        status: 200,
        json: providerView({
          management: 'Owner',
          canStoreApiKeys: true,
          allowedBaseUrls: [hostedBase, localBase],
        }),
      },
      [`PUT ${providerPath}`]: { status: 200, json: saved },
    })
    const { wrapper } = await mountAppAt('/settings')
    await flushPromises()

    await controlLabelled(wrapper, 'Use a provider for text embeddings').trigger('click')
    await flushPromises()
    await controlLabelled(wrapper, 'Model name').setValue('embed-small')
    await controlLabelled(wrapper, 'Dimensions').setValue('768')
    await controlLabelled(wrapper, 'Enter a key').trigger('click')
    await flushPromises()
    await controlLabelled(wrapper, 'New API key').setValue('sk-synthetic-fixture')
    expect(wrapper.get('button[aria-label="Show API key"]').attributes('aria-pressed')).toBe(
      'false',
    )
    await sectionForm(wrapper, 'AI enrichment').get('form').trigger('submit')
    await flushPromises()

    expect(requestsTo(requests, 'PUT', providerPath).map((request) => request.body)).toEqual([
      {
        vision: null,
        embeddings: {
          baseUrl: hostedBase,
          model: 'embed-small',
          apiKeyAction: 'replace',
          apiKey: 'sk-synthetic-fixture',
          dimensions: 768,
          sendDimensions: false,
        },
      },
    ])
    expect(wrapper.text()).toContain('AI provider settings saved.')
    expect(wrapper.text()).toContain('Running')
    expect(wrapper.html()).not.toContain('sk-synthetic-fixture')
    const keep = controlLabelled(wrapper, 'Keep the saved key')
    expect(keep.attributes('aria-checked')).toBe('true')

    // A saved key never follows a new endpoint, and a private HTTP endpoint takes no key.
    await controlLabelled(wrapper, 'Endpoint').setValue(localBase)
    await flushPromises()
    expect(wrapper.text()).toContain('The saved key belongs to the previous endpoint.')
    expect(controlLabelled(wrapper, 'Remove the key').attributes('aria-checked')).toBe('true')
    expect(controlLabelled(wrapper, 'Enter a new key').attributes('disabled')).toBeDefined()
  })

  it('checks provider fields before saving', async () => {
    const { requests } = stubSettings({
      [`GET ${providerPath}`]: {
        status: 200,
        json: providerView({ management: 'Owner', allowedBaseUrls: [hostedBase] }),
      },
    })
    const { wrapper } = await mountAppAt('/settings')
    await flushPromises()

    await controlLabelled(wrapper, 'Use a provider for text embeddings').trigger('click')
    await flushPromises()
    await controlLabelled(wrapper, 'Dimensions').setValue('5000')
    await sectionForm(wrapper, 'AI enrichment').get('form').trigger('submit')
    await flushPromises()

    expect(wrapper.text()).toContain('Enter the model name the provider expects.')
    expect(wrapper.text()).toContain('Enter a whole number from 1 to 4,096.')
    expect(document.activeElement).toBe(controlLabelled(wrapper, 'Model name').element)
    expect(requestsTo(requests, 'PUT', providerPath)).toEqual([])
    expect(controlLabelled(wrapper, 'Enter a key').attributes('disabled')).toBeDefined()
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
