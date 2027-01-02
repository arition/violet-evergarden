import { flushPromises, mount } from '@vue/test-utils'
import type { VueWrapper } from '@vue/test-utils'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { fakeBrowser } from 'wxt/testing/fake-browser'
import type { BackgroundService } from '@/background/backgroundService'
import { isBackgroundRequest } from '@/lib/backgroundMessages'
import type { BackgroundReply } from '@/lib/backgroundMessages'
import type { QueuedCapture, WebpageCaptureRequest } from '@/lib/captureContract'
import { emptyExtensionMetrics } from '@/lib/extensionStatus'
import type { CaptureCounters, ExtensionStatus, OutboxLimits } from '@/lib/extensionStatus'
import { defaultPassiveCaptureThresholds } from '@/lib/passiveCapturePolicy'
import { formatBytes, formatDateTime } from '@/lib/statusText'
import { BackgroundHarness, serverOrigin } from '@/test/backgroundHarness'
import { installDialogMethods } from '@/test/dialogStub'
import { imageCapture, webpageCapture } from '@/test/captureFixtures'
import {
  fixtureApprovalCode,
  fixtureDeviceToken,
  fixtureManualToken,
} from '@/test/fakeVioletServer'
import { buildExtensionStatus, statusFixtureNow } from '@/test/statusFixtures'
import OptionsApp from './OptionsApp.vue'

let harness: BackgroundHarness
let service: BackgroundService
let wrapper: VueWrapper | undefined

beforeEach(async () => {
  installDialogMethods()
  fakeBrowser.reset()
  vi.useFakeTimers({ toFake: ['setInterval', 'clearInterval'] })
  harness = new BackgroundHarness()
  service = (await harness.start()).service
  harness.connectPages(service)
})

afterEach(() => {
  wrapper?.unmount()
  wrapper = undefined
  vi.useRealTimers()
  vi.restoreAllMocks()
})

async function mountSettings() {
  wrapper = mount(OptionsApp, { attachTo: document.body })
  await vi.waitFor(() => expect(wrapper?.find('h2').exists()).toBe(true))
  return wrapper
}

/** Finds a button by the start of its text, failing the test if it is missing. */
function findButton(settings: VueWrapper, label: string) {
  const button = settings.findAll('button').find((candidate) => candidate.text().startsWith(label))
  if (button === undefined) {
    throw new Error(`No button labelled ${label}`)
  }
  return button
}

/** Answers the open confirmation dialog with the button that has this exact label. */
async function answerDialog(settings: VueWrapper, label: string) {
  const dialog = settings.find('dialog[open]')
  const button = dialog.findAll('button').find((candidate) => candidate.text() === label)
  if (button === undefined) {
    throw new Error(`No open dialog with a ${label} button`)
  }
  await button.trigger('click')
}

/** Lets the page's five-second refresh run once and settle. */
async function refreshOnce() {
  vi.advanceTimersByTime(5_000)
  await flushPromises()
}

describe('OptionsApp pairing', () => {
  it('pairs with the server once the owner approves the request', async () => {
    const settings = await mountSettings()
    expect(settings.get('h2').text()).toBe('Connect to your server')

    await settings.get('#server-url').setValue('violet.example.test')
    await settings.get('#device-name').setValue('Work laptop')
    await settings.get('form').trigger('submit')

    expect(fakeBrowser.permissions.request).toHaveBeenCalledWith({
      origins: [`${serverOrigin}/*`],
    })
    await vi.waitFor(() => expect(settings.text()).toContain(fixtureApprovalCode))
    expect(settings.text()).toContain('Waiting for approval')
    expect(document.activeElement?.textContent).toContain('Approve this browser in Violet')

    harness.server.isApproved = true
    harness.now += 5_000
    await refreshOnce()

    await vi.waitFor(() => expect(settings.get('h2').text()).toBe('Connected server'))
    expect(settings.text()).toContain(serverOrigin)
    expect(settings.text()).toContain('Test browser')
    expect(settings.html()).not.toContain(fixtureDeviceToken)
  })

  it('explains a plain HTTP address without asking for access or contacting it', async () => {
    const settings = await mountSettings()

    await settings.get('#server-url').setValue('http://violet.example.test')
    await settings.get('form').trigger('submit')

    expect(settings.text()).toContain('Violet only pairs over HTTPS')
    expect(settings.get('#server-url').attributes('aria-invalid')).toBe('true')
    expect(document.activeElement?.id).toBe('server-url')
    expect(fakeBrowser.permissions.request).not.toHaveBeenCalled()
    expect(harness.server.requests).toEqual([])
  })

  it('does not contact the server when the owner declines access', async () => {
    vi.mocked(fakeBrowser.permissions.request).mockResolvedValue(false as never)
    const settings = await mountSettings()

    await settings.get('#server-url').setValue(serverOrigin)
    await settings.get('form').trigger('submit')

    await vi.waitFor(() =>
      expect(settings.text()).toContain(
        `Allow access to ${serverOrigin} so the extension can reach your server.`,
      ),
    )
    expect(harness.server.requests).toEqual([])
  })

  it('connects with a manual token after the server accepts it', async () => {
    const settings = await mountSettings()

    await settings.get('#server-url').setValue(serverOrigin)
    await settings.get('#method-token').setValue(true)
    const tokenInput = settings.get('#device-token')
    expect(tokenInput.attributes('type')).toBe('password')
    await findButton(settings, 'Show').trigger('click')
    expect(tokenInput.attributes('type')).toBe('text')
    await tokenInput.setValue(fixtureManualToken)
    expect(settings.get('button[type="submit"]').text()).toBe('Verify and save token')
    await settings.get('form').trigger('submit')

    await vi.waitFor(() => expect(settings.get('h2').text()).toBe('Connected server'))
    expect(settings.html()).not.toContain(fixtureManualToken)
  })

  it('copies the pending pairing code to the clipboard', async () => {
    const writeText = vi.fn<(text: string) => Promise<void>>().mockResolvedValue(undefined)
    Object.defineProperty(navigator, 'clipboard', {
      value: { writeText },
      configurable: true,
    })
    const settings = await mountSettings()

    await settings.get('#server-url').setValue(serverOrigin)
    await settings.get('form').trigger('submit')
    await vi.waitFor(() => expect(settings.text()).toContain(fixtureApprovalCode))

    await findButton(settings, 'Copy').trigger('click')
    await flushPromises()

    expect(writeText).toHaveBeenCalledWith(fixtureApprovalCode)
    expect(settings.text()).toContain('Copied')
  })

  it('disconnects only after the owner confirms', async () => {
    await harness.pair(service)
    const settings = await mountSettings()
    expect(settings.get('h2').text()).toBe('Connected server')

    await findButton(settings, 'Disconnect').trigger('click')
    await answerDialog(settings, 'Cancel')
    await flushPromises()
    expect((await service.status()).connection).not.toBeNull()

    await findButton(settings, 'Disconnect').trigger('click')
    await answerDialog(settings, 'Disconnect')

    await vi.waitFor(() => expect(settings.get('h2').text()).toBe('Connect to your server'))
    expect((await service.status()).connection).toBeNull()
    expect(harness.grantedOrigins.has(`${serverOrigin}/*`)).toBe(false)
  })

  it('asks the owner to pair again after the server rejects the token', async () => {
    await harness.pair(service)
    harness.server.revoke(fixtureDeviceToken)
    await service.queueCapture(webpageCapture(1))
    await service.resume()

    const settings = await mountSettings()

    expect(settings.get('h2').text()).toBe('Connect to your server')
    expect(settings.text()).toContain('no longer accepts this browser’s token')
    expect((settings.get('#server-url').element as HTMLInputElement).value).toBe(serverOrigin)
  })
})

describe('OptionsApp outbox', () => {
  it('shows captures waiting for an unreachable server and sends them on request', async () => {
    await harness.pair(service)
    harness.server.captureMode = 'offline'
    await service.queueCapture(webpageCapture(1))
    await service.queueCapture(imageCapture(2))
    await service.resume()

    const settings = await mountSettings()
    expect(settings.text()).toContain('2 captures')
    expect(settings.text()).toContain('The server can’t be reached')

    harness.server.captureMode = 'online'
    await findButton(settings, 'Send now').trigger('click')

    await vi.waitFor(() =>
      expect(harness.server.acceptedCaptures).toMatchObject([
        webpageCapture(1).request,
        imageCapture(2).request,
      ]),
    )
    await vi.waitFor(() => expect(settings.text()).not.toContain('can’t be reached'))
    expect(settings.text()).toContain('0 of 500 captures')
  })

  it('retries only conflicts on request and lets the owner discard other refusals', async () => {
    await harness.pair(service)
    harness.server.captureStatusByPath.set('/api/ingest/image', 400)
    harness.server.captureMode = 409
    await service.queueCapture(imageCapture(1))
    await service.queueCapture({
      kind: 'webpage',
      request: {
        tier: 'Vault',
        url: 'https://example.com/page',
        htmlSnapshot: '<p>Saved</p>',
        visualSnapshot: btoa('screenshot'),
      },
    })
    await service.resume()
    const original = harness.captureRequests().at(-1)?.body
    harness.server.captureMode = 'online'
    await service.deliverNow()
    expect(harness.captureRequests()).toHaveLength(2)

    const settings = await mountSettings()
    expect(settings.text()).toContain('screenshot')
    await findButton(settings, 'Retry conflicts').trigger('click')
    await vi.waitFor(() => expect(settings.text()).not.toContain('Retry conflicts'))
    expect(harness.server.acceptedCaptures).toEqual([original])
    expect(harness.captureRequests()).toHaveLength(3)
    expect(settings.text()).toContain('The server found the capture invalid: 1 capture')
    expect(settings.text()).not.toContain('private server detail')

    await findButton(settings, 'Discard 1 capture').trigger('click')
    expect(settings.get('dialog[open] h1').text()).toBe('Discard 1 capture?')
    await answerDialog(settings, 'Discard')

    await vi.waitFor(() => expect(settings.text()).not.toContain('Refused by the server'))
    expect(settings.text()).toContain('0 of 500 captures')
  })

  it('sends captures from an earlier connection only when the owner chooses to', async () => {
    await harness.pair(service)
    harness.server.revoke(fixtureDeviceToken)
    await service.queueCapture(webpageCapture(1))
    await service.resume()
    await service.handleRequest({
      type: 'token/save',
      serverUrl: serverOrigin,
      deviceName: 'Test browser',
      token: fixtureManualToken,
    })

    const settings = await mountSettings()
    expect(settings.text()).toContain(`1 capture for ${serverOrigin}`)
    expect(harness.server.acceptedCaptures).toEqual([])

    await findButton(settings, 'Send with this connection').trigger('click')

    await vi.waitFor(() =>
      expect(harness.server.acceptedCaptures).toMatchObject([webpageCapture(1).request]),
    )
    await vi.waitFor(() =>
      expect(settings.text()).not.toContain('Queued under an earlier connection'),
    )
  })
})

describe('OptionsApp passive capture', () => {
  const article = { url: 'https://news.example.com/story', incognito: false }

  /** Waits until the page has finished its last request and enabled its controls again. */
  async function waitUntilIdle(settings: VueWrapper) {
    await vi.waitFor(() =>
      expect(findButton(settings, 'Add rule').attributes('disabled')).toBeUndefined(),
    )
  }

  function submitRule(settings: VueWrapper) {
    return settings.get('form[aria-labelledby="domain-rules-heading"]').trigger('submit')
  }

  it('pauses and resumes passive capture from the switch', async () => {
    await harness.pair(service)
    const settings = await mountSettings()
    const pause = settings.get('[role="switch"]')
    expect(pause.element.closest('label')?.textContent).toContain(
      'Pause passive capture everywhere',
    )
    expect((pause.element as HTMLInputElement).checked).toBe(false)

    await pause.setValue(true)
    await vi.waitFor(async () =>
      expect(await service.passiveCaptureFor(article)).toEqual({
        capture: 'none',
        reason: 'paused',
      }),
    )

    await waitUntilIdle(settings)
    expect((pause.element as HTMLInputElement).checked).toBe(true)
    await pause.setValue(false)
    await vi.waitFor(async () =>
      expect((await service.passiveCaptureFor(article)).capture).toBe('pages-and-images'),
    )
  })

  it('asks the browser for website access from a click and gives it back', async () => {
    await harness.pair(service)
    const settings = await mountSettings()
    expect(settings.text()).toContain('Passive capture needs your browser’s permission')

    await findButton(settings, 'Allow access to websites').trigger('click')
    await vi.waitFor(() => expect(settings.text()).toContain('Remove website access'))
    expect(fakeBrowser.permissions.request).toHaveBeenCalledWith({
      origins: ['http://*/*', 'https://*/*'],
    })
    expect((await service.status()).websiteAccess).toBe(true)
    // The pause switch is separate from the browser grant.
    expect((settings.get('[role="switch"]').element as HTMLInputElement).checked).toBe(false)

    await findButton(settings, 'Remove website access').trigger('click')
    await vi.waitFor(() => expect(settings.text()).toContain('Allow access to websites'))
    expect((await service.status()).websiteAccess).toBe(false)
    // The single server origin stays granted, so queued captures can still be sent.
    expect(harness.grantedOrigins.has(`${serverOrigin}/*`)).toBe(true)
  })

  it('explains when the browser refuses website access', async () => {
    vi.mocked(fakeBrowser.permissions.request).mockResolvedValue(false as never)
    const settings = await mountSettings()

    await findButton(settings, 'Allow access to websites').trigger('click')

    await vi.waitFor(() =>
      expect(settings.get('[role="alert"]').text()).toContain(
        'The browser didn’t allow access to websites',
      ),
    )
  })

  it('lists the built-in exclusions and says they are not exhaustive', async () => {
    const settings = await mountSettings()

    expect(settings.text()).toContain('Private and incognito windows')
    expect(settings.text()).toContain('Banks and payment services')
    expect(settings.text()).toContain('can miss a site')
    expect(settings.text()).toContain('Passive capture starts once this browser is paired.')
  })

  it('adds a Pages Only rule, changes it and removes it', async () => {
    await harness.pair(service)
    const settings = await mountSettings()
    expect(settings.text()).toContain('No domain rules yet.')

    await settings.get('#rule-domain').setValue('https://News.Example.com/today')
    await settings.get('#rule-mode').setValue('pages-only')
    await submitRule(settings)

    await vi.waitFor(() =>
      expect(settings.find('[aria-label="Rule for news.example.com"]').exists()).toBe(true),
    )
    await waitUntilIdle(settings)
    const ruleSelect = settings.get('[aria-label="Rule for news.example.com"]')
    expect((ruleSelect.element as HTMLSelectElement).value).toBe('pages-only')
    expect((settings.get('#rule-domain').element as HTMLInputElement).value).toBe('')
    expect((await service.passiveCaptureFor(article)).capture).toBe('pages')

    await ruleSelect.setValue('block')
    await vi.waitFor(async () =>
      expect(await service.passiveCaptureFor(article)).toEqual({
        capture: 'none',
        reason: 'blocked-domain',
      }),
    )
    await waitUntilIdle(settings)

    await findButton(settings, 'Remove').trigger('click')
    await vi.waitFor(() => expect(settings.text()).toContain('No domain rules yet.'))
    expect(document.activeElement?.id).toBe('rule-domain')
    expect((await service.passiveCaptureFor(article)).capture).toBe('pages-and-images')
  })

  it('explains a domain it cannot read without saving a rule', async () => {
    const settings = await mountSettings()

    await settings.get('#rule-domain').setValue('not a domain')
    await submitRule(settings)

    expect(settings.text()).toContain('Enter a domain such as example.com, or an IP address.')
    expect(settings.get('#rule-domain').attributes('aria-invalid')).toBe('true')
    expect(document.activeElement?.id).toBe('rule-domain')
    expect((await service.status()).passiveCapture.rules).toEqual([])
  })
})

describe('OptionsApp capture thresholds', () => {
  const fieldSelectors = {
    pageDwell: '#threshold-page-dwell',
    imageWait: '#threshold-image-wait',
    imageArea: '#threshold-image-area',
    imageSize: '#threshold-image-size',
    maxImages: '#threshold-max-images',
  } as const

  type ThresholdFieldValues = Record<keyof typeof fieldSelectors, string>

  const defaultFieldValues: ThresholdFieldValues = {
    pageDwell: '10',
    imageWait: '1.5',
    imageArea: '50',
    imageSize: '300',
    maxImages: '32',
  }

  const customFieldValues: ThresholdFieldValues = {
    pageDwell: '25',
    imageWait: '2.5',
    imageArea: '75',
    imageSize: '400',
    maxImages: '10',
  }

  const customThresholds = {
    pageDwellMs: 25_000,
    imageVisibleMs: 2_500,
    imageVisiblePercent: 75,
    minImageSidePx: 400,
    maxImagesPerRoute: 10,
  }

  function getThresholdForm(settings: VueWrapper) {
    return settings.get('form[aria-labelledby="thresholds-heading"]')
  }

  /** Reads what each threshold field currently shows. */
  function readFields(settings: VueWrapper): ThresholdFieldValues {
    const entries = Object.entries(fieldSelectors).map(([key, selector]) => [
      key,
      (settings.get(selector).element as HTMLInputElement).value,
    ])
    return Object.fromEntries(entries) as ThresholdFieldValues
  }

  /** Types into the specified threshold fields. */
  async function fillFields(settings: VueWrapper, values: Partial<ThresholdFieldValues>) {
    for (const [key, value] of Object.entries(values)) {
      await settings.get(fieldSelectors[key as keyof typeof fieldSelectors]).setValue(value)
    }
  }

  function readIntro(settings: VueWrapper) {
    return settings.get('section[aria-labelledby="passive-heading"] p').text()
  }

  async function readStoredThresholds() {
    return (await service.status()).passiveCapture.thresholds
  }

  it('shows the default thresholds with their units, ranges and the tall image note', async () => {
    const settings = await mountSettings()
    const form = getThresholdForm(settings)

    expect(readFields(settings)).toEqual(defaultFieldValues)
    expect(form.text()).toContain('Page dwell time (seconds)')
    expect(form.text()).toContain('Image visibility wait (seconds)')
    expect(form.text()).toContain('Image visible area (%)')
    expect(form.text()).toContain('Minimum image size (pixels)')
    expect(form.text()).toContain('Maximum images per route')
    expect(form.text()).toContain('50 to 4,096 pixels')
    expect(form.text()).toContain('At 100%, images taller than the window may never be saved.')
    expect(form.text()).toContain('next page load or route change')
    expect(settings.get(fieldSelectors.pageDwell).attributes('aria-invalid')).toBeUndefined()
    expect(readIntro(settings)).toContain('saves pages you read for 10 seconds')
    expect(findButton(settings, 'Reset to defaults').attributes('disabled')).toBeDefined()
  })

  it('explains each value it cannot use, focuses the first one and saves nothing', async () => {
    const settings = await mountSettings()

    await fillFields(settings, {
      imageWait: '1.25',
      imageArea: '105',
      imageSize: '49',
      maxImages: '1e2',
    })
    await getThresholdForm(settings).trigger('submit')
    await flushPromises()

    const form = getThresholdForm(settings)
    expect(form.text()).toContain(
      'Enter a number of seconds from 0.5 to 30, with at most one decimal place.',
    )
    expect(form.text()).toContain('Enter a whole percentage from 10 to 100.')
    expect(form.text()).toContain('Enter a whole number of pixels from 50 to 4,096.')
    expect(form.text()).toContain('Enter a whole number from 1 to 200.')
    expect(settings.get(fieldSelectors.pageDwell).attributes('aria-invalid')).toBeUndefined()
    for (const selector of [
      fieldSelectors.imageWait,
      fieldSelectors.imageArea,
      fieldSelectors.imageSize,
      fieldSelectors.maxImages,
    ]) {
      expect(settings.get(selector).attributes('aria-invalid')).toBe('true')
    }
    expect(document.activeElement?.id).toBe('threshold-image-wait')
    expect(getThresholdForm(settings).get('[role="status"]').text()).toBe('')
    expect(await readStoredThresholds()).toEqual(defaultPassiveCaptureThresholds)

    await fillFields(settings, { pageDwell: '10.5', imageWait: '2' })
    await getThresholdForm(settings).trigger('submit')
    await flushPromises()

    expect(getThresholdForm(settings).text()).toContain(
      'Enter a whole number of seconds from 1 to 300.',
    )
    expect(settings.get(fieldSelectors.imageWait).attributes('aria-invalid')).toBeUndefined()
    expect(document.activeElement?.id).toBe('threshold-page-dwell')
    expect(await readStoredThresholds()).toEqual(defaultPassiveCaptureThresholds)
  })

  it('saves custom thresholds, confirms it and shows the new dwell time', async () => {
    const settings = await mountSettings()

    await fillFields(settings, customFieldValues)
    await getThresholdForm(settings).trigger('submit')

    await vi.waitFor(() =>
      expect(getThresholdForm(settings).get('[role="status"]').text()).toBe(
        'Capture thresholds saved.',
      ),
    )
    expect(await readStoredThresholds()).toEqual(customThresholds)
    expect(readIntro(settings)).toContain('saves pages you read for 25 seconds')
    expect(readFields(settings)).toEqual(customFieldValues)

    // Once saved, the form follows what the background stores again.
    await service.handleRequest({
      type: 'passive/set-thresholds',
      thresholds: { ...customThresholds, pageDwellMs: 1_000 },
    })
    await refreshOnce()
    expect(readFields(settings).pageDwell).toBe('1')
    expect(readIntro(settings)).toContain('saves pages you read for 1 second and')
  })

  it('resets custom thresholds to the defaults and confirms it', async () => {
    await service.handleRequest({ type: 'passive/set-thresholds', thresholds: customThresholds })
    const settings = await mountSettings()
    expect(readFields(settings).pageDwell).toBe('25')

    await findButton(settings, 'Reset to defaults').trigger('click')

    await vi.waitFor(() =>
      expect(getThresholdForm(settings).get('[role="status"]').text()).toBe(
        'Capture thresholds reset to defaults.',
      ),
    )
    expect(await readStoredThresholds()).toEqual(defaultPassiveCaptureThresholds)
    expect(readFields(settings)).toEqual(defaultFieldValues)
    expect(readIntro(settings)).toContain('saves pages you read for 10 seconds')
    expect(findButton(settings, 'Reset to defaults').attributes('disabled')).toBeDefined()
    expect(document.activeElement?.id).toBe('threshold-page-dwell')
  })

  it('offers a reset for unsaved edits and throws them away', async () => {
    const settings = await mountSettings()

    await fillFields(settings, { maxImages: '12' })
    expect(findButton(settings, 'Reset to defaults').attributes('disabled')).toBeUndefined()
    await findButton(settings, 'Reset to defaults').trigger('click')

    await vi.waitFor(() => expect(readFields(settings)).toEqual(defaultFieldValues))
    expect(await readStoredThresholds()).toEqual(defaultPassiveCaptureThresholds)
  })

  it('keeps unsaved edits when the page refreshes its status', async () => {
    const settings = await mountSettings()

    await fillFields(settings, { pageDwell: '42' })
    await service.handleRequest({ type: 'passive/set-thresholds', thresholds: customThresholds })
    await refreshOnce()
    await refreshOnce()

    expect(readFields(settings)).toMatchObject({ pageDwell: '42', imageArea: '50' })
    // The intro describes what is saved, not what is being typed.
    expect(readIntro(settings)).toContain('saves pages you read for 25 seconds')

    await fillFields(settings, { imageWait: '0.6' })
    await getThresholdForm(settings).trigger('submit')
    await vi.waitFor(async () =>
      expect(await readStoredThresholds()).toEqual({
        pageDwellMs: 42_000,
        imageVisibleMs: 600,
        imageVisiblePercent: 50,
        minImageSidePx: 300,
        maxImagesPerRoute: 32,
      }),
    )
  })
})

describe('OptionsApp metrics', () => {
  /** Rows of one metrics table section, mapping row label to Today and All time cell text. */
  type MetricsGroupRows = Record<string, [today: string, allTime: string]>

  /** Metrics table cells keyed by group heading, then row label. */
  type MetricsTable = Record<string, MetricsGroupRows>

  /** Rendered text and `<time datetime>` attribute for one row in the metrics timestamp list. */
  interface TimestampEntry {
    text: string
    datetime: string | null
  }

  const oneMinuteMs = 60_000
  const oneHourMs = 60 * oneMinuteMs
  const oneDayMs = 24 * oneHourMs

  const zeroTierRows: MetricsGroupRows = {
    'Stream pages': ['0', '0'],
    'Stream images': ['0', '0'],
    'Vault pages': ['0', '0'],
    'Vault images': ['0', '0'],
  }

  /** Metrics table of a fresh or reset browser. */
  const zeroMetricsTable: MetricsTable = {
    Captured: zeroTierRows,
    'Sent to the server': zeroTierRows,
    Delivery: {
      'Images already on the server': ['0', '0'],
      Uploaded: [formatBytes(0), formatBytes(0)],
      'Saved by deduplication': [formatBytes(0), formatBytes(0)],
      'Temporary retries': ['0', '0'],
      'Refused by server': ['0', '0'],
      'Not saved: outbox full or too large': ['0', '0'],
    },
  }

  /** Collapses whitespace runs so text split across template lines reads as rendered. */
  function normalizeText(element: { text(): string }): string {
    return element.text().replace(/\s+/g, ' ').trim()
  }

  /** Returns the Activity and metrics section on the Settings page. */
  function getMetricsSection(settings: VueWrapper) {
    return settings.get('section[aria-labelledby="metrics-heading"]')
  }

  /** Reads the metrics table by group heading and row label into Today and All time pairs. */
  function readMetricsTable(settings: VueWrapper): MetricsTable {
    const table: MetricsTable = {}
    for (const group of getMetricsSection(settings).get('table').findAll('tbody')) {
      const rows: MetricsGroupRows = {}
      for (const row of group.findAll('tr')) {
        const label = row.find('th[scope="row"]')
        if (!label.exists()) {
          continue
        }
        const [today = '', allTime = ''] = row.findAll('td').map((cell) => cell.text())
        rows[label.text()] = [today, allTime]
      }
      table[group.get('th[scope="rowgroup"]').text()] = rows
    }
    return table
  }

  /** Reads the timestamp summary list under the metrics table, keyed by term label. */
  function readTimestamps(settings: VueWrapper): Record<string, TimestampEntry> {
    const list = getMetricsSection(settings).get('dl')
    const details = list.findAll('dd')
    return Object.fromEntries(
      list.findAll('dt').map((term, index) => {
        const detail = details[index]
        const time = detail?.find('time')
        const entry: TimestampEntry = {
          text: detail?.text() ?? '',
          datetime: time?.exists() ? (time.attributes('datetime') ?? null) : null,
        }
        return [term.text(), entry]
      }),
    )
  }

  /** Formats a millisecond timestamp as its rendered text and ISO `datetime` attribute. */
  function formatTimestampEntry(timestampMs: number): TimestampEntry {
    return { text: formatDateTime(timestampMs), datetime: new Date(timestampMs).toISOString() }
  }

  /** Builds the expected timestamp list before any captures exist or right after a reset. */
  function buildEmptyTimestamps(startedAt: number): Record<string, TimestampEntry> {
    return {
      'Counting since': formatTimestampEntry(startedAt),
      'Last captured': { text: 'Never', datetime: null },
      'Last sent': { text: 'Not yet', datetime: null },
    }
  }

  /** Reads the normalized text of each recent activity entry, in display order. */
  function readRecentActivity(settings: VueWrapper): string[] {
    return getMetricsSection(settings).findAll('ol > li').map(normalizeText)
  }

  /** Extracts the synthetic capture title from each recent activity entry, in display order. */
  function readActivityTitles(settings: VueWrapper): Array<string | undefined> {
    return readRecentActivity(settings).map((text) => text.match(/Synthetic [\w ]+? \d+/)?.[0])
  }

  /** Reads the outbox summary value shown next to Waiting to send. */
  function readWaitingToSend(settings: VueWrapper): string {
    const list = settings.get('section[aria-labelledby="outbox-heading"] dl')
    const index = list.findAll('dt').findIndex((term) => term.text() === 'Waiting to send')
    const detail = list.findAll('dd')[index]
    if (detail === undefined) {
      throw new Error('The outbox does not show Waiting to send')
    }
    return normalizeText(detail)
  }

  /** Replaces the background listener with a stub that answers every request with `status`. */
  function serveStatus(status: ExtensionStatus): void {
    fakeBrowser.runtime.onMessage.removeAllListeners()
    fakeBrowser.runtime.onMessage.addListener((message, _sender, sendResponse) => {
      if (!isBackgroundRequest(message)) {
        return false
      }
      const reply: BackgroundReply = { status, problem: null, retryAfterSeconds: null }
      sendResponse(reply)
      return true
    })
  }

  /** Restarts the background over the existing databases with custom outbox limits. */
  async function restartBackground(outboxLimits: OutboxLimits): Promise<void> {
    fakeBrowser.runtime.onMessage.removeAllListeners()
    service = (await harness.start({ outboxLimits })).service
    harness.connectPages(service)
  }

  /** Queues each capture through the background, throwing if any capture is refused. */
  async function queueCaptures(captures: readonly QueuedCapture[]): Promise<void> {
    for (const capture of captures) {
      const result = await service.queueCapture(capture)
      if (!result.ok) {
        throw new Error(`Expected the capture to be queued, got ${result.reason}.`)
      }
    }
  }

  /** Returns 9:00 local time on the calendar day after `timestampMs`. */
  function getNextLocalMorning(timestampMs: number): number {
    const date = new Date(timestampMs)
    return new Date(date.getFullYear(), date.getMonth(), date.getDate() + 1, 9).getTime()
  }

  /** Builds a Stream webpage capture with custom request fields. */
  function buildStreamPageCapture(
    index: number,
    overrides: Partial<WebpageCaptureRequest>,
  ): QueuedCapture {
    return {
      kind: 'webpage',
      request: {
        tier: 'Stream',
        url: `https://example.com/articles/${index}`,
        title: `Synthetic article ${index}`,
        readableMarkdown: 'Fixture text.',
        ...overrides,
      },
    }
  }

  /** Builds a Vault webpage capture with an HTML snapshot. */
  function buildVaultPageCapture(index: number): QueuedCapture {
    return {
      kind: 'webpage',
      request: {
        tier: 'Vault',
        url: `https://example.com/saved/${index}`,
        title: `Synthetic vault page ${index}`,
        htmlSnapshot: `<p>Saved ${index}</p>`,
      },
    }
  }

  /** Builds a passive viewport image capture with a precomputed hash and sensitive source URL. */
  function buildViewportImageCapture(sha256: string): QueuedCapture {
    return {
      kind: 'image',
      request: {
        tier: 'Stream',
        sha256,
        bytes: btoa('synthetic viewport image'),
        url: 'https://images.example.com/cat.png',
        sourcePageUrl: 'https://example.com/gallery?token=secret#top',
        title: 'Synthetic gallery 1',
      },
    }
  }

  it('shows zeroed counters and empty history before anything is captured', async () => {
    const startedAt = harness.now
    const settings = await mountSettings()

    expect(readMetricsTable(settings)).toEqual(zeroMetricsTable)
    expect(readTimestamps(settings)).toEqual(buildEmptyTimestamps(startedAt))
    expect(getMetricsSection(settings).text()).toContain('Nothing captured yet.')
    expect(readWaitingToSend(settings)).toBe('0 captures')
  })

  it('shows each Today and All-time counter in its own row', async () => {
    const today: CaptureCounters = {
      queued: { stream: { webpage: 1, image: 2 }, vault: { webpage: 3, image: 4 } },
      delivered: { stream: { webpage: 5, image: 6 }, vault: { webpage: 7, image: 8 } },
      dedupHits: 9,
      bytesUploaded: 512,
      bytesSaved: 1_536,
      retries: 10,
      quarantined: 11,
      dropped: 12,
    }
    const allTime: CaptureCounters = {
      queued: { stream: { webpage: 101, image: 102 }, vault: { webpage: 103, image: 104 } },
      delivered: { stream: { webpage: 105, image: 106 }, vault: { webpage: 107, image: 108 } },
      dedupHits: 109,
      bytesUploaded: 3 * 1024 * 1024,
      bytesSaved: 5 * 1024,
      retries: 110,
      quarantined: 111,
      dropped: 112,
    }
    const startedAt = statusFixtureNow - 7 * oneDayMs
    const lastCapturedAt = statusFixtureNow - 2 * oneHourMs
    const lastDeliveredAt = statusFixtureNow - oneHourMs
    serveStatus(
      buildExtensionStatus({
        metrics: {
          ...emptyExtensionMetrics(startedAt),
          today,
          allTime,
          lastCapturedAt,
          lastDeliveredAt,
        },
      }),
    )

    const settings = await mountSettings()

    const columnHeaders = getMetricsSection(settings)
      .findAll('thead th[scope="col"]')
      .map((header) => header.text())
    expect(columnHeaders).toEqual(['Today', 'All time'])
    expect(readMetricsTable(settings)).toEqual({
      Captured: {
        'Stream pages': ['1', '101'],
        'Stream images': ['2', '102'],
        'Vault pages': ['3', '103'],
        'Vault images': ['4', '104'],
      },
      'Sent to the server': {
        'Stream pages': ['5', '105'],
        'Stream images': ['6', '106'],
        'Vault pages': ['7', '107'],
        'Vault images': ['8', '108'],
      },
      Delivery: {
        'Images already on the server': ['9', '109'],
        Uploaded: [formatBytes(512), formatBytes(3 * 1024 * 1024)],
        'Saved by deduplication': [formatBytes(1_536), formatBytes(5 * 1024)],
        'Temporary retries': ['10', '110'],
        'Refused by server': ['11', '111'],
        'Not saved: outbox full or too large': ['12', '112'],
      },
    })
    expect(readTimestamps(settings)).toEqual({
      'Counting since': formatTimestampEntry(startedAt),
      'Last captured': formatTimestampEntry(lastCapturedAt),
      'Last sent': formatTimestampEntry(lastDeliveredAt),
    })
  })

  it('starts Today over at local midnight while All time keeps counting', async () => {
    const startedAt = harness.now
    await harness.pair(service)
    await queueCaptures([webpageCapture(1), imageCapture(2)])
    await service.deliverNow()

    const nextMorningAt = getNextLocalMorning(harness.now)
    harness.now = nextMorningAt
    await queueCaptures([webpageCapture(3), buildVaultPageCapture(4)])
    await service.deliverNow()

    const settings = await mountSettings()

    const expectedTierRows: MetricsGroupRows = {
      'Stream pages': ['1', '2'],
      'Stream images': ['0', '0'],
      'Vault pages': ['1', '1'],
      'Vault images': ['0', '1'],
    }
    expect(readMetricsTable(settings)).toMatchObject({
      Captured: expectedTierRows,
      'Sent to the server': expectedTierRows,
    })
    expect(readTimestamps(settings)).toEqual({
      'Counting since': formatTimestampEntry(startedAt),
      'Last captured': formatTimestampEntry(nextMorningAt),
      'Last sent': formatTimestampEntry(nextMorningAt),
    })
  })

  it('shows deduplication savings, retries, refusals and local drops', async () => {
    await restartBackground({ maxEntries: 500, maxEntryBytes: 2_000, maxTotalBytes: 1_000_000 })
    await harness.pair(service)
    const storedHash = 'a'.repeat(64)
    harness.server.storedImageHashes.add(storedHash)
    harness.server.captureMode = 'offline'
    await queueCaptures([webpageCapture(1), buildViewportImageCapture(storedHash)])
    await service.resume()
    harness.server.captureMode = 'online'
    harness.now += oneMinuteMs
    await service.deliverNow()

    harness.server.captureStatusByPath.set('/api/ingest/image', 400)
    await queueCaptures([imageCapture(3)])
    await service.deliverNow()
    const dropResult = await service.queueCapture(
      buildStreamPageCapture(4, { readableMarkdown: 'Long synthetic text. '.repeat(200) }),
    )
    expect(dropResult.ok).toBe(false)
    const { bytesUploaded, bytesSaved } = (await service.status()).metrics.today
    expect(bytesSaved).toBeGreaterThan(0)

    const settings = await mountSettings()

    expect(readMetricsTable(settings)).toMatchObject({
      Captured: {
        'Stream pages': ['1', '1'],
        'Stream images': ['1', '1'],
        'Vault images': ['1', '1'],
      },
      'Sent to the server': {
        'Stream pages': ['1', '1'],
        'Stream images': ['1', '1'],
        'Vault images': ['0', '0'],
      },
      Delivery: {
        'Images already on the server': ['1', '1'],
        Uploaded: [formatBytes(bytesUploaded), formatBytes(bytesUploaded)],
        'Saved by deduplication': [formatBytes(bytesSaved), formatBytes(bytesSaved)],
        'Temporary retries': ['1', '1'],
        'Refused by server': ['1', '1'],
        'Not saved: outbox full or too large': ['1', '1'],
      },
    })

    const activityRows = readRecentActivity(settings)
    expect(readActivityTitles(settings)).toEqual([
      'Synthetic article 4',
      'Synthetic image 3',
      'Synthetic gallery 1',
      'Synthetic article 1',
    ])
    expect(activityRows[0]).toContain('Stream · Webpage')
    expect(activityRows[0]).toContain('Not saved because it was too large to queue')
    expect(activityRows[1]).toContain('Vault · Image')
    expect(activityRows[1]).toContain('The server found the capture invalid')
    expect(activityRows[2]).toContain('Stream · Image')
    expect(activityRows[2]).toContain('Sent, image already on the server')
    expect(activityRows[2]).toContain(`saved ${formatBytes(bytesSaved)}`)
    expect(activityRows[2]).toContain('example.com')
    expect(activityRows[3]).toContain('Stream · Webpage Sent')
    expect(getMetricsSection(settings).text()).not.toMatch(/secret|gallery\?|#top/)
  })

  it('splits captures waiting to send into Stream and Vault', async () => {
    await harness.pair(service)
    harness.server.captureMode = 'offline'
    await queueCaptures([webpageCapture(1), webpageCapture(2), imageCapture(3)])
    await service.resume()

    const settings = await mountSettings()
    expect(readWaitingToSend(settings)).toBe('3 captures (2 Stream, 1 Vault)')

    harness.server.captureMode = 'online'
    await findButton(settings, 'Send now').trigger('click')

    await vi.waitFor(() => expect(readWaitingToSend(settings)).toBe('0 captures'))
  })

  it('lists the 20 newest captures with only their host names', async () => {
    await harness.pair(service)
    const captures = Array.from({ length: 25 }, (_, offset) => {
      const index = offset + 1
      return buildStreamPageCapture(index, {
        url: `https://site-${index}.example.com/articles/${index}?token=secret#comments`,
      })
    })
    await queueCaptures(captures)
    await service.deliverNow()

    const settings = await mountSettings()

    const expectedIndexes = Array.from({ length: 20 }, (_, offset) => 25 - offset)
    expect(readActivityTitles(settings)).toEqual(
      expectedIndexes.map((index) => `Synthetic article ${index}`),
    )
    for (const [position, entry] of readRecentActivity(settings).entries()) {
      expect(entry).toContain(`site-${expectedIndexes[position]}.example.com`)
      expect(entry).toContain('Stream · Webpage Sent')
    }
    expect(getMetricsSection(settings).text()).not.toMatch(/secret|comments|\/articles/)
    // The activity log keeps only 20 entries, while counters include all 25 captures.
    expect(readMetricsTable(settings)['Sent to the server']?.['Stream pages']).toEqual(['25', '25'])
  })

  it('keeps metrics and recent activity after disconnecting and pairing again', async () => {
    await harness.pair(service)
    await queueCaptures([webpageCapture(1), imageCapture(2)])
    await service.deliverNow()
    const deliveredAt = harness.now
    const expectedTitles = ['Synthetic image 2', 'Synthetic article 1']
    const settings = await mountSettings()
    const initialTable = readMetricsTable(settings)
    expect(initialTable).toMatchObject({
      'Sent to the server': { 'Stream pages': ['1', '1'], 'Vault images': ['1', '1'] },
    })
    expect(readActivityTitles(settings)).toEqual(expectedTitles)

    await findButton(settings, 'Disconnect').trigger('click')
    await answerDialog(settings, 'Disconnect')
    await vi.waitFor(() => expect(settings.get('h2').text()).toBe('Connect to your server'))

    expect(readMetricsTable(settings)).toEqual(initialTable)
    expect(readActivityTitles(settings)).toEqual(expectedTitles)
    expect(readTimestamps(settings)['Last sent']).toEqual(formatTimestampEntry(deliveredAt))

    await settings.get('#server-url').setValue(serverOrigin)
    await settings.get('#method-token').setValue(true)
    await settings.get('#device-token').setValue(fixtureManualToken)
    await settings.get('form').trigger('submit')
    await vi.waitFor(() => expect(settings.get('h2').text()).toBe('Connected server'))

    expect(readMetricsTable(settings)).toEqual(initialTable)
    expect(readActivityTitles(settings)).toEqual(expectedTitles)
  })

  it('resets counters and recent activity only after the owner confirms', async () => {
    await harness.pair(service)
    await queueCaptures([webpageCapture(1)])
    await service.deliverNow()
    harness.server.captureMode = 'offline'
    await queueCaptures([imageCapture(2)])
    await service.resume()
    const expectedTitles = ['Synthetic image 2', 'Synthetic article 1']
    const settings = await mountSettings()
    const initialTable = readMetricsTable(settings)
    expect(initialTable).toMatchObject({ Captured: { 'Stream pages': ['1', '1'] } })
    expect(readActivityTitles(settings)).toEqual(expectedTitles)

    harness.now += oneHourMs
    const resetAt = harness.now
    await findButton(settings, 'Reset metrics').trigger('click')
    expect(settings.get('dialog[open] h1').text()).toBe('Reset metrics?')
    await answerDialog(settings, 'Cancel')
    await flushPromises()

    expect(readMetricsTable(settings)).toEqual(initialTable)
    expect(readActivityTitles(settings)).toEqual(expectedTitles)
    expect((await service.status()).metrics.recent).toHaveLength(2)

    await findButton(settings, 'Reset metrics').trigger('click')
    await answerDialog(settings, 'Reset')

    await vi.waitFor(() =>
      expect(getMetricsSection(settings).text()).toContain('Nothing captured yet.'),
    )
    expect(readRecentActivity(settings)).toEqual([])
    expect(readMetricsTable(settings)).toEqual(zeroMetricsTable)
    expect(readTimestamps(settings)).toEqual(buildEmptyTimestamps(resetAt))
    // Resetting metrics leaves queued captures in the outbox.
    expect(readWaitingToSend(settings)).toBe('1 capture (0 Stream, 1 Vault)')
  })
})
