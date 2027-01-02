import { mount } from '@vue/test-utils'
import type { VueWrapper } from '@vue/test-utils'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { fakeBrowser } from 'wxt/testing/fake-browser'
import type { BackgroundService } from '@/background/backgroundService'
import { isBackgroundRequest } from '@/lib/backgroundMessages'
import type {
  BackgroundProblem,
  BackgroundReply,
  BackgroundRequest,
} from '@/lib/backgroundMessages'
import type {
  CurrentTabSessionProgress,
  CurrentTabStatus,
  ExtensionStatus,
  PassiveTabOffReason,
  RecentActivityItem,
} from '@/lib/extensionStatus'
import { maxDomainRules } from '@/lib/passiveCapturePolicy'
import type { DomainRule } from '@/lib/passiveCapturePolicy'
import { websiteAccessOrigins } from '@/lib/websiteAccess'
import { BackgroundHarness, serverOrigin } from '@/test/backgroundHarness'
import { webpageCapture } from '@/test/captureFixtures'
import {
  buildExtensionStatus,
  buildOutboxSummary,
  buildPassiveCaptureSettings,
  statusFixtureNow,
} from '@/test/statusFixtures'
import { VaultPageHarness } from '@/test/vaultPageHarness'
import PopupApp from './PopupApp.vue'

let harness: BackgroundHarness
let service: BackgroundService
let activePopup: VueWrapper | undefined

/** Hostname of the active tab opened in scripted popup tests. */
const pageHost = 'news.example.com'

/** Initial status and request hook for `ScriptedBackground`. */
interface ScriptedBackgroundOptions {
  status?: ExtensionStatus
  tabStatus?: CurrentTabStatus | null
  onRequest?: (request: BackgroundRequest) => BackgroundProblem | void
}

/** Optional overrides for a tab status where passive capture is active. */
interface CapturingTabOptions {
  capture?: 'pages' | 'pages-and-images'
  effectiveRule?: DomainRule
  exactHostRule?: DomainRule
}

/** Optional host and domain rules for a tab status where passive capture is off. */
interface SkippedTabOptions {
  host?: string | null
  effectiveRule?: DomainRule
  exactHostRule?: DomainRule
}

/**
 * Background stand-in for popup tests that exercise states hard to reach through the full
 * service. Replies to page requests with `status` and `tabStatus`, and runs `onRequest` before
 * each reply so a test can update state or return a problem.
 */
class ScriptedBackground {
  status: ExtensionStatus
  tabStatus: CurrentTabStatus | null
  onRequest: (request: BackgroundRequest) => BackgroundProblem | void
  private readonly requests: BackgroundRequest[] = []

  constructor(options: ScriptedBackgroundOptions = {}) {
    this.status = options.status ?? buildExtensionStatus()
    this.tabStatus = options.tabStatus ?? null
    this.onRequest = options.onRequest ?? (() => undefined)
    // Replace the real background listener that `beforeEach` connected.
    fakeBrowser.runtime.onMessage.removeAllListeners()
    fakeBrowser.runtime.onMessage.addListener((message, _sender, sendResponse) => {
      if (!isBackgroundRequest(message)) {
        return false
      }
      sendResponse(this.answer(message))
      return true
    })
  }

  /** Requests other than the popup's routine status reads, in order. */
  get actionRequests(): BackgroundRequest[] {
    return this.requests.filter(
      (request) => request.type !== 'status' && request.type !== 'tab/status',
    )
  }

  /** Opens an active tab on `pageHost` and mounts the popup against this background. */
  async mountPopup(): Promise<VueWrapper> {
    await openActiveTab()
    return mountPopup()
  }

  private answer(request: BackgroundRequest): BackgroundReply {
    this.requests.push(request)
    const problem = this.onRequest(request) ?? null
    const reply: BackgroundReply = { status: this.status, problem, retryAfterSeconds: null }
    if (request.type !== 'tab/status') {
      return reply
    }
    // Stamp the queried tab ID onto the scripted status so tests do not have to track tab IDs.
    const tabStatus = this.tabStatus === null ? null : { ...this.tabStatus, tabId: request.tabId }
    return { ...reply, tabStatus }
  }
}

/** Opens a focused window with an active tab on `pageHost`. */
async function openActiveTab(): Promise<void> {
  const browserWindow = await fakeBrowser.windows.create({ focused: true })
  await fakeBrowser.tabs.create({
    url: `https://${pageHost}/story`,
    active: true,
    windowId: browserWindow?.id,
  })
}

/** Mounts the popup on `document.body` after unmounting any earlier instance, and waits for status. */
async function mountPopup(): Promise<VueWrapper> {
  activePopup?.unmount()
  activePopup = mount(PopupApp, { attachTo: document.body })
  await vi.waitFor(() =>
    expect(activePopup?.find('[aria-label="Sync status"]').exists()).toBe(true),
  )
  return activePopup
}

/** Opens an active tab and mounts the popup against a scripted background. */
function mountScriptedPopup(options: ScriptedBackgroundOptions = {}): Promise<VueWrapper> {
  return new ScriptedBackground(options).mountPopup()
}

/** Builds active passive-capture status for a tab on `pageHost`. */
function buildCapturingTabStatus(
  progress: CurrentTabSessionProgress | null,
  options: CapturingTabOptions = {},
): CurrentTabStatus {
  return {
    tabId: 1,
    host: pageHost,
    effectiveRule: options.effectiveRule ?? options.exactHostRule ?? null,
    exactHostRule: options.exactHostRule ?? null,
    capture: options.capture ?? 'pages-and-images',
    progress,
  }
}

/** Builds skipped passive-capture status for a tab on `pageHost` unless another `host` is given. */
function buildSkippedTabStatus(
  reason: PassiveTabOffReason,
  options: SkippedTabOptions = {},
): CurrentTabStatus {
  return {
    tabId: 1,
    host: options.host === undefined ? pageHost : options.host,
    effectiveRule: options.effectiveRule ?? options.exactHostRule ?? null,
    exactHostRule: options.exactHostRule ?? null,
    capture: 'none',
    reason,
  }
}

/** Builds a delivered recent-activity entry recorded one minute ago. */
function buildActivityItem(
  index: number,
  overrides: Partial<RecentActivityItem> = {},
): RecentActivityItem {
  const timestamp = Date.now() - 60_000
  return {
    id: `activity-${index}`,
    tier: 'Stream',
    kind: 'webpage',
    host: `site-${index}.example.com`,
    title: `Synthetic article ${index}`,
    outcome: 'delivered',
    reason: null,
    byteSize: 2_048,
    savedBytes: 0,
    createdAt: timestamp,
    updatedAt: timestamp,
    ...overrides,
  }
}

/** Returns the sync health pill at the top of the popup. */
function getSyncPill(popup: VueWrapper) {
  return popup.get('[aria-label="Sync status"] [role="status"]')
}

/** Finds the landmark section labelled by a heading with the given text. */
function findSectionByHeading(popup: VueWrapper, heading: string) {
  return popup.findAll('section[aria-labelledby]').find((section) => {
    const headingId = section.attributes('aria-labelledby')
    if (!headingId) {
      return false
    }
    const headingElement = popup.find(`#${headingId}`)
    return headingElement.exists() && headingElement.text() === heading
  })
}

/** Returns the "This page" section, or throws if it is absent. */
function getPageCard(popup: VueWrapper) {
  const card = findSectionByHeading(popup, 'This page')
  if (card === undefined) {
    throw new Error('No "This page" card')
  }
  return card
}

/** Returns the button in the alert banner with the given label, or throws if it is absent. */
function getAlertButton(popup: VueWrapper, label: string) {
  const button = popup
    .get('[role="alert"]')
    .findAll('button')
    .find((candidate) => candidate.text() === label)
  if (button === undefined) {
    throw new Error(`No alert button labelled ${label}`)
  }
  return button
}

/** Reads whether the passive capture switch is turned on. */
function isPassiveCaptureOn(popup: VueWrapper): boolean {
  return (popup.get('[role="switch"]').element as HTMLInputElement).checked
}

/** Waits until the passive capture switch finishes its request and re-enables. */
async function waitForSwitchEnabled(popup: VueWrapper): Promise<void> {
  await vi.waitFor(() =>
    expect((popup.get('[role="switch"]').element as HTMLInputElement).disabled).toBe(false),
  )
}

/** Reads the selected value of the host domain-rule picker. */
function readSelectedHostRule(popup: VueWrapper): string {
  return (popup.get('#popup-site-rule').element as HTMLSelectElement).value
}

/** Reads the text of each item in the "Today" summary list. */
function readTodayCounters(popup: VueWrapper): string[] {
  return popup
    .get('[aria-label="Today"]')
    .findAll('li')
    .map((item) => item.text())
}

beforeEach(async () => {
  fakeBrowser.reset()
  harness = new BackgroundHarness()
  service = (await harness.start()).service
  harness.connectPages(service)
})

afterEach(() => {
  activePopup?.unmount()
  activePopup = undefined
  document.body.innerHTML = ''
  vi.restoreAllMocks()
})

describe('PopupApp', () => {
  it('renders the extension title and purpose copy', async () => {
    const popup = await mountPopup()

    expect(popup.get('h1').text()).toBe('Violet Evergarden')
    expect(popup.text()).toContain(
      'Save the webpages and images you browse to your self-hosted memory.',
    )
  })

  it('says when the extension is not connected to a server', async () => {
    const popup = await mountPopup()

    expect(popup.text()).toContain('Not connected')
  })

  it('shows the connected server and captures waiting to send', async () => {
    await harness.pair(service)
    harness.server.captureMode = 'offline'
    await service.queueCapture(webpageCapture(1))
    await service.resume()

    const popup = await mountPopup()

    expect(popup.text()).toContain(`Connected to ${serverOrigin}`)
    expect(popup.text()).toContain('1 waiting to send')
  })
})

describe('PopupApp passive capture', () => {
  it('says whether passive capture is on, waiting for website access or paused', async () => {
    await harness.pair(service)
    const withoutAccess = await mountPopup()
    expect(withoutAccess.text()).toContain('Passive capture needs access to websites.')

    harness.grantWebsiteAccess()
    const withAccess = await mountPopup()
    expect(isPassiveCaptureOn(withAccess)).toBe(true)
    expect(withAccess.text()).not.toContain('Passive capture needs access to websites.')

    await service.handleRequest({ type: 'passive/set-paused', paused: true })
    const paused = await mountPopup()
    expect(isPassiveCaptureOn(paused)).toBe(false)
  })
})

describe('PopupApp Save to Vault', () => {
  it('saves the current page with tags and notes and says it is queued', async () => {
    const page = new VaultPageHarness()
    await harness.pair(service)
    await page.openTab({ title: 'Synthetic harbour article' })
    document.body.insertAdjacentHTML('beforeend', '<article><h1>Harbour</h1></article>')
    const popup = await mountPopup()

    await vi.waitFor(() => expect(popup.text()).toContain('Synthetic harbour article'))
    harness.server.captureMode = 'offline'
    await popup.get('#vault-tags').setValue('harbour, dawn,  harbour ')
    await popup.get('#vault-notes').setValue('Read on the train')
    await popup.get('form').trigger('submit')

    await vi.waitFor(() =>
      expect(popup.findAll('[role="status"]').at(-1)?.text()).toBe(
        'Saved. It goes to Vault as soon as the server answers.',
      ),
    )
    await vi.waitFor(() => expect(popup.text()).toContain('1 waiting to send'))
    harness.server.captureMode = 'online'
    await service.deliverNow()
    await vi.waitFor(() => expect(harness.server.acceptedCaptures).toHaveLength(1))
    expect(harness.server.acceptedCaptures[0]).toMatchObject({
      tier: 'Vault',
      tags: ['harbour', 'dawn'],
      notes: 'Read on the train',
    })
    expect((popup.get('#vault-tags').element as HTMLInputElement).value).toBe('')
  })

  it('keeps the owner on the form when there are too many tags', async () => {
    const page = new VaultPageHarness()
    await harness.pair(service)
    await page.openTab()
    const popup = await mountPopup()

    await vi.waitFor(() => expect(popup.find('#vault-tags').exists()).toBe(true))
    const tags = Array.from({ length: 33 }, (_, index) => `tag ${index}`).join(',')
    await popup.get('#vault-tags').setValue(tags)
    await popup.get('form').trigger('submit')

    expect(popup.text()).toContain('Use up to 32 tags of up to 256 characters each.')
    expect(popup.get('#vault-tags').attributes('aria-invalid')).toBe('true')
    expect(document.activeElement).toBe(popup.get('#vault-tags').element)
    expect(page.injections).toEqual([])
  })

  it('rejects tags and notes containing null characters before saving', async () => {
    const page = new VaultPageHarness()
    await harness.pair(service)
    await page.openTab()
    const popup = await mountPopup()

    await vi.waitFor(() => expect(popup.find('#vault-tags').exists()).toBe(true))
    await popup.get('#vault-tags').setValue('clean, bad\0tag')
    await popup.get('form').trigger('submit')
    expect(popup.get('#vault-tags').attributes('aria-invalid')).toBe('true')

    await popup.get('#vault-tags').setValue('clean')
    await popup.get('#vault-notes').setValue('bad\0note')
    await popup.get('form').trigger('submit')
    expect(popup.text()).toContain('Notes can’t contain null characters.')
    expect(page.injections).toEqual([])
  })

  it('explains why a private window can’t be saved', async () => {
    const page = new VaultPageHarness()
    await harness.pair(service)
    await page.openTab({ incognito: true })
    const popup = await mountPopup()

    await vi.waitFor(() => expect(popup.text()).toContain('Pages in private windows aren’t saved.'))
    expect(popup.find('form').exists()).toBe(false)
  })
})

describe('PopupApp sync health pill', () => {
  const retryAt = statusFixtureNow + 60_000

  it.each<[string, string, Partial<ExtensionStatus>]>([
    ['an idle pairing', 'Synced', {}],
    ['an upload in flight', 'Syncing', { syncing: true }],
    ['pending captures in the outbox', 'Syncing', { outbox: buildOutboxSummary({ pending: 2 }) }],
    [
      'a busy server with a retry scheduled',
      'Retrying',
      { delivery: { problem: 'busy', failures: 1, nextAttemptAt: retryAt } },
    ],
    [
      'an unreachable server with a retry scheduled',
      'Offline',
      { delivery: { problem: 'unreachable', failures: 2, nextAttemptAt: retryAt } },
    ],
    [
      'a delivery failure that stopped retrying',
      'Attention',
      { delivery: { problem: 'refused', failures: 1, nextAttemptAt: null } },
    ],
    [
      'a quarantined capture',
      'Attention',
      { outbox: buildOutboxSummary({ quarantined: [{ reason: 'invalid', count: 1 }] }) },
    ],
    [
      'a rejected device token',
      'Token rejected',
      {
        connection: null,
        issue: { kind: 'credentials-rejected', serverOrigin, at: statusFixtureNow },
      },
    ],
    ['an unpaired install', 'Not connected', { connection: null }],
    [
      'a pending pairing request',
      'Waiting for approval',
      {
        connection: null,
        pairing: {
          serverOrigin,
          deviceName: 'Laptop',
          approvalCode: 'ABCD-EFGH',
          expiresAt: statusFixtureNow + 600_000,
        },
      },
    ],
  ])('shows %s as %s', async (_scenario, expectedLabel, overrides) => {
    const popup = await mountScriptedPopup({ status: buildExtensionStatus(overrides) })

    expect(getSyncPill(popup).text()).toBe(expectedLabel)
  })

  it('reads Synced for a real healthy pairing and Offline once delivery fails', async () => {
    await harness.pair(service)
    harness.grantWebsiteAccess()
    const synced = await mountPopup()
    expect(getSyncPill(synced).text()).toBe('Synced')

    harness.server.captureMode = 'offline'
    await service.queueCapture(webpageCapture(1))
    await service.resume()
    const offline = await mountPopup()
    expect(getSyncPill(offline).text()).toBe('Offline')
  })
})

describe('PopupApp current page card', () => {
  it.each<[string, CurrentTabStatus, string]>([
    [
      'observing',
      buildCapturingTabStatus({ phase: 'observing', imagesCaptured: 0 }),
      'Observing. The page is captured once you’ve read it for 10 seconds.',
    ],
    [
      'captured with images',
      buildCapturingTabStatus({ phase: 'captured', imagesCaptured: 3 }),
      'Captured for Stream, plus 3 images.',
    ],
    [
      'captured with one image',
      buildCapturingTabStatus({ phase: 'captured', imagesCaptured: 1 }),
      'Captured for Stream, plus 1 image.',
    ],
    [
      'captured without images',
      buildCapturingTabStatus({ phase: 'captured', imagesCaptured: 0 }),
      'Captured for Stream.',
    ],
    [
      'waiting for the page to report',
      buildCapturingTabStatus(null),
      'Passive capture is on for this page.',
    ],
    [
      'skipped as banking',
      buildSkippedTabStatus('banking'),
      'Banking and payment pages aren’t captured.',
    ],
    [
      'skipped by a Block Domain rule',
      buildSkippedTabStatus('blocked-domain', {
        exactHostRule: { domain: pageHost, mode: 'block' },
      }),
      'A Block Domain rule covers this site.',
    ],
    [
      'skipped without website access',
      buildSkippedTabStatus('website-access-missing'),
      'Not captured until you allow access to websites.',
    ],
    ['skipped while paused', buildSkippedTabStatus('paused'), 'Passive capture is paused.'],
    [
      'skipped in a private window',
      buildSkippedTabStatus('private-tab'),
      'Pages in private windows aren’t captured.',
    ],
  ])('describes a page that is %s', async (_state, tabStatus, expectedSummary) => {
    const popup = await mountScriptedPopup({ tabStatus })

    const cardText = getPageCard(popup).text()
    expect(cardText).toContain(pageHost)
    expect(cardText).toContain(expectedSummary)
  })

  it('says when a site rule keeps images out', async () => {
    const popup = await mountScriptedPopup({
      tabStatus: buildCapturingTabStatus(null, {
        capture: 'pages',
        exactHostRule: { domain: pageHost, mode: 'pages-only' },
      }),
    })

    expect(getPageCard(popup).text()).toContain('Images aren’t captured on this site.')
    expect(readSelectedHostRule(popup)).toBe('pages-only')
  })

  it('explains that a site rule can’t override a built-in exclusion', async () => {
    const popup = await mountScriptedPopup({ tabStatus: buildSkippedTabStatus('banking') })

    expect(getPageCard(popup).text()).toContain('Domain rules can’t turn this check off.')
  })

  it('hides the page card until the browser is paired', async () => {
    const popup = await mountScriptedPopup({
      status: buildExtensionStatus({ connection: null }),
      tabStatus: buildSkippedTabStatus('not-paired'),
    })

    expect(getSyncPill(popup).text()).toBe('Not connected')
    expect(findSectionByHeading(popup, 'This page')).toBeUndefined()
    expect(popup.find('[role="switch"]').exists()).toBe(false)
  })
})

describe('PopupApp quick pause switch', () => {
  it('pauses and resumes passive capture in the real background', async () => {
    await harness.pair(service)
    harness.grantWebsiteAccess()
    const popup = await mountPopup()
    expect(isPassiveCaptureOn(popup)).toBe(true)

    await popup.get('[role="switch"]').setValue(false)
    await waitForSwitchEnabled(popup)
    expect(isPassiveCaptureOn(popup)).toBe(false)
    expect((await service.status()).passiveCapture.paused).toBe(true)

    await popup.get('[role="switch"]').setValue(true)
    await waitForSwitchEnabled(popup)
    expect(isPassiveCaptureOn(popup)).toBe(true)
    expect((await service.status()).passiveCapture.paused).toBe(false)
  })

  it('updates the page card after pausing and resuming', async () => {
    const background = new ScriptedBackground({
      tabStatus: buildCapturingTabStatus({ phase: 'observing', imagesCaptured: 0 }),
    })
    background.onRequest = (request) => {
      if (request.type === 'passive/set-paused') {
        background.status = buildExtensionStatus({
          passiveCapture: buildPassiveCaptureSettings({ paused: request.paused }),
        })
        background.tabStatus = request.paused
          ? buildSkippedTabStatus('paused')
          : buildCapturingTabStatus(null)
      }
    }
    const popup = await background.mountPopup()

    await popup.get('[role="switch"]').setValue(false)
    await waitForSwitchEnabled(popup)
    expect(getPageCard(popup).text()).toContain('Passive capture is paused.')
    expect(isPassiveCaptureOn(popup)).toBe(false)

    await popup.get('[role="switch"]').setValue(true)
    await waitForSwitchEnabled(popup)
    expect(getPageCard(popup).text()).toContain('Passive capture is on for this page.')
    expect(isPassiveCaptureOn(popup)).toBe(true)
    expect(background.actionRequests).toEqual([
      { type: 'passive/set-paused', paused: true },
      { type: 'passive/set-paused', paused: false },
    ])
  })

  it('puts the switch back and explains why when pausing fails', async () => {
    const popup = await mountScriptedPopup({
      tabStatus: buildCapturingTabStatus(null),
      onRequest: (request) => (request.type === 'passive/set-paused' ? 'not-connected' : undefined),
    })

    await popup.get('[role="switch"]').setValue(false)

    await vi.waitFor(() => expect(popup.text()).toContain('Connect to a server first.'))
    expect(isPassiveCaptureOn(popup)).toBe(true)
  })
})

describe('PopupApp quick domain rule', () => {
  it('sets a rule for the current host and shows its effect', async () => {
    const background = new ScriptedBackground({
      tabStatus: buildCapturingTabStatus({ phase: 'observing', imagesCaptured: 0 }),
    })
    background.onRequest = (request) => {
      if (request.type === 'passive/set-rule') {
        const rule: DomainRule = { domain: request.domain, mode: request.mode }
        background.status = buildExtensionStatus({
          passiveCapture: buildPassiveCaptureSettings({ rules: [rule] }),
        })
        background.tabStatus = buildSkippedTabStatus('blocked-domain', { exactHostRule: rule })
      }
    }
    const popup = await background.mountPopup()
    expect(getPageCard(popup).text()).toContain(`Rule for ${pageHost}`)
    expect(readSelectedHostRule(popup)).toBe('')

    await popup.get('#popup-site-rule').setValue('block')

    await vi.waitFor(() =>
      expect(getPageCard(popup).text()).toContain('A Block Domain rule covers this site.'),
    )
    expect(readSelectedHostRule(popup)).toBe('block')
    expect(background.actionRequests).toEqual([
      { type: 'passive/set-rule', domain: pageHost, mode: 'block' },
    ])
  })

  it('removes the exact-host rule when the owner picks no rule', async () => {
    const rule: DomainRule = { domain: pageHost, mode: 'pages-only' }
    const background = new ScriptedBackground({
      status: buildExtensionStatus({
        passiveCapture: buildPassiveCaptureSettings({ rules: [rule] }),
      }),
      tabStatus: buildCapturingTabStatus(null, { capture: 'pages', exactHostRule: rule }),
    })
    background.onRequest = (request) => {
      if (request.type === 'passive/remove-rule') {
        background.status = buildExtensionStatus()
        background.tabStatus = buildCapturingTabStatus(null)
      }
    }
    const popup = await background.mountPopup()
    expect(readSelectedHostRule(popup)).toBe('pages-only')

    await popup.get('#popup-site-rule').setValue('')

    await vi.waitFor(() =>
      expect(getPageCard(popup).text()).not.toContain('Images aren’t captured on this site.'),
    )
    expect(readSelectedHostRule(popup)).toBe('')
    expect(background.actionRequests).toEqual([{ type: 'passive/remove-rule', domain: pageHost }])
  })

  it('puts the previous rule back and explains why when saving fails', async () => {
    const popup = await mountScriptedPopup({
      tabStatus: buildCapturingTabStatus(null),
      onRequest: (request) => (request.type === 'passive/set-rule' ? 'too-many-rules' : undefined),
    })

    await popup.get('#popup-site-rule').setValue('always-stream')

    await vi.waitFor(() =>
      expect(popup.text()).toContain(`You can keep up to ${maxDomainRules} domain rules.`),
    )
    expect(readSelectedHostRule(popup)).toBe('')
  })

  it('names a rule inherited from a parent domain', async () => {
    const popup = await mountScriptedPopup({
      tabStatus: buildCapturingTabStatus(null, {
        effectiveRule: { domain: 'example.com', mode: 'pages-only' },
      }),
    })

    expect(readSelectedHostRule(popup)).toBe('')
    expect(popup.get('#popup-site-rule option[value=""]').text()).toBe(
      'Same as example.com (Pages Only: pages, no images)',
    )
  })

  it('explains that a parent Block Domain rule wins over the host rule', async () => {
    const popup = await mountScriptedPopup({
      tabStatus: buildSkippedTabStatus('blocked-domain', {
        effectiveRule: { domain: 'example.com', mode: 'block' },
        exactHostRule: { domain: pageHost, mode: 'always-stream' },
      }),
    })

    expect(readSelectedHostRule(popup)).toBe('always-stream')
    expect(getPageCard(popup).text()).toContain(
      'The Block Domain rule for example.com covers this site and wins over the rule here.',
    )
  })

  it.each<[string, CurrentTabStatus]>([
    ['a private window', buildSkippedTabStatus('private-tab')],
    ['a page without a web host', buildSkippedTabStatus('unsupported-url', { host: null })],
    ['a local network page', buildSkippedTabStatus('local-network', { host: '192.168.1.20' })],
    [
      'a Violet server page',
      buildSkippedTabStatus('violet-server', { host: 'violet.example.test' }),
    ],
    ['unreadable settings', buildSkippedTabStatus('settings-unavailable')],
  ])('offers no rule picker for %s', async (_case, tabStatus) => {
    const popup = await mountScriptedPopup({ tabStatus })

    expect(popup.find('#popup-site-rule').exists()).toBe(false)
  })
})

describe('PopupApp alert banner', () => {
  it('sends queued captures from the delivery alert', async () => {
    await harness.pair(service)
    harness.grantWebsiteAccess()
    harness.server.captureMode = 'offline'
    await service.queueCapture(webpageCapture(1))
    await service.resume()
    const popup = await mountPopup()
    expect(popup.get('[role="alert"]').text()).toContain(
      'The server can’t be reached. Captures stay in this browser until it responds.',
    )

    harness.server.captureMode = 'online'
    await getAlertButton(popup, 'Send now').trigger('click')

    await vi.waitFor(() => expect(harness.server.acceptedCaptures).toHaveLength(1))
    await vi.waitFor(() => expect(popup.find('[role="alert"]').exists()).toBe(false))
    expect(getSyncPill(popup).text()).toBe('Synced')
  })

  it('asks the browser for website access from the alert and clears it once granted', async () => {
    await harness.pair(service)
    const popup = await mountPopup()
    expect(popup.get('[role="alert"]').text()).toContain(
      'Passive capture needs access to websites. Allow it to start capturing.',
    )

    await getAlertButton(popup, 'Allow access').trigger('click')

    expect(fakeBrowser.permissions.request).toHaveBeenCalledWith({ origins: websiteAccessOrigins })
    await vi.waitFor(() => expect(popup.find('[role="alert"]').exists()).toBe(false))
  })

  it('says passive capture stays off when the browser refuses website access', async () => {
    await harness.pair(service)
    vi.mocked(fakeBrowser.permissions.request).mockImplementationOnce((async () => false) as never)
    const popup = await mountPopup()

    await getAlertButton(popup, 'Allow access').trigger('click')

    await vi.waitFor(() =>
      expect(popup.get('[role="alert"]').text()).toContain(
        'The browser didn’t allow access to websites, so passive capture stays off.',
      ),
    )
  })

  it('asks for server access from the alert, then sends queued captures', async () => {
    const background = new ScriptedBackground({
      status: buildExtensionStatus({
        outbox: buildOutboxSummary({ pending: 1 }),
        delivery: { problem: 'permission-missing', failures: 1, nextAttemptAt: null },
      }),
    })
    const popup = await background.mountPopup()
    expect(popup.get('[role="alert"]').text()).toContain(
      'The browser no longer lets the extension reach this server. Allow access to resume.',
    )

    await getAlertButton(popup, 'Allow access').trigger('click')

    expect(fakeBrowser.permissions.request).toHaveBeenCalledWith({
      origins: [`${serverOrigin}/*`],
    })
    await vi.waitFor(() => expect(background.actionRequests).toEqual([{ type: 'outbox/deliver' }]))
  })

  it.each<[string, Partial<ExtensionStatus>, string]>([
    [
      'refused captures',
      { outbox: buildOutboxSummary({ quarantined: [{ reason: 'conflict', count: 2 }] }) },
      'The server refused 2 captures. Review them in settings.',
    ],
    [
      'a full outbox',
      { outbox: buildOutboxSummary({ entryCount: 100 }) },
      'The outbox is full. New captures are refused until queued ones are sent or discarded.',
    ],
    [
      'a rejected token',
      {
        connection: null,
        issue: { kind: 'credentials-rejected', serverOrigin, at: statusFixtureNow },
      },
      'The server no longer accepts this browser. Pair again in settings.',
    ],
  ])('opens settings from the alert for %s', async (_case, overrides, expectedAlertText) => {
    const openOptionsPage = vi
      .spyOn(fakeBrowser.runtime, 'openOptionsPage')
      .mockResolvedValue(undefined)
    const close = vi.spyOn(window, 'close').mockImplementation(() => undefined)
    const popup = await mountScriptedPopup({ status: buildExtensionStatus(overrides) })
    expect(popup.get('[role="alert"]').text()).toContain(expectedAlertText)

    await getAlertButton(popup, 'Open settings').trigger('click')

    expect(openOptionsPage).toHaveBeenCalledOnce()
    expect(close).toHaveBeenCalledOnce()
  })

  it('shows no alert while everything is healthy', async () => {
    const popup = await mountScriptedPopup()

    expect(popup.find('[role="alert"]').exists()).toBe(false)
  })
})

describe('PopupApp today summary and recent activity', () => {
  it('counts today’s pages, images and pending captures and says when it last synced', async () => {
    const status = buildExtensionStatus({ outbox: buildOutboxSummary({ pending: 1 }) })
    status.metrics.today.queued = {
      stream: { webpage: 3, image: 5 },
      vault: { webpage: 1, image: 2 },
    }
    status.metrics.lastDeliveredAt = Date.now() - 5 * 60_000
    const popup = await mountScriptedPopup({ status })

    expect(readTodayCounters(popup)).toEqual([
      '4 pages today',
      '7 images today',
      '1 waiting to send',
    ])
    expect(popup.text()).toContain('Last synced 5m ago')
  })

  it('uses singular counts and says when nothing has synced yet', async () => {
    const status = buildExtensionStatus()
    status.metrics.today.queued.stream = { webpage: 1, image: 1 }
    const popup = await mountScriptedPopup({ status })

    expect(readTodayCounters(popup)).toEqual(['1 page today', '1 image today', '0 waiting to send'])
    expect(popup.text()).toContain('Nothing synced yet')
  })

  it('lists the five newest captures with tier, kind, name and outcome once expanded', async () => {
    const status = buildExtensionStatus()
    status.metrics.recent = [
      buildActivityItem(1),
      buildActivityItem(2, { tier: 'Vault', kind: 'image', outcome: 'deduped', savedBytes: 512 }),
      buildActivityItem(3, { host: null, title: 'Untitled harbour notes', outcome: 'queued' }),
      buildActivityItem(4, { outcome: 'quarantined', reason: 'conflict' }),
      buildActivityItem(5, { outcome: 'dropped', reason: 'outbox-full' }),
      buildActivityItem(6),
      buildActivityItem(7),
    ]
    const popup = await mountScriptedPopup({ status })

    const summary = popup.get('details summary')
    expect(summary.text()).toBe('Recent activity (5)')
    expect(popup.text()).not.toContain('site-1.example.com')

    await summary.trigger('click')

    await vi.waitFor(() => expect(popup.get('details').findAll('li')).toHaveLength(5))
    const rows = popup
      .get('details')
      .findAll('li')
      .map((row) => row.text())
    expect(rows[0]).toContain('site-1.example.com')
    expect(rows[0]).toContain('Stream · Webpage')
    expect(rows[0]).toContain('Sent')
    expect(rows[1]).toContain('Vault · Image')
    expect(rows[1]).toContain('Sent, image already on the server')
    expect(rows[2]).toContain('Untitled harbour notes')
    expect(rows[2]).toContain('Waiting to send')
    expect(rows[3]).toContain('The server reported a conflict')
    expect(rows[4]).toContain('Not saved because the outbox was full')
    expect(popup.text()).not.toContain('site-6.example.com')
    expect(popup.text()).not.toContain('site-7.example.com')
  })

  it('shows an empty recent activity list when nothing has been captured', async () => {
    const popup = await mountScriptedPopup()

    const summary = popup.get('details summary')
    expect(summary.text()).toBe('Recent activity (0)')
    await summary.trigger('click')

    await vi.waitFor(() => expect(popup.get('details').text()).toContain('Nothing captured yet.'))
  })
})
