import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { fakeBrowser } from 'wxt/testing/fake-browser'
import { emptyExtensionMetrics } from '@/lib/extensionStatus'
import type { ExtensionStatus } from '@/lib/extensionStatus'
import { BackgroundHarness } from '@/test/backgroundHarness'
import { imageCapture, webpageCapture } from '@/test/captureFixtures'
import { fixtureDeviceToken } from '@/test/fakeVioletServer'
import {
  buildExtensionStatus,
  buildOutboxSummary,
  buildPassiveCaptureSettings,
  statusFixtureNow,
} from '@/test/statusFixtures'
import { ToolbarBadge, toolbarBadgeColors, toolbarBadgeViewOf } from './toolbarBadge'
import type { ToolbarBadgeKind } from './toolbarBadge'
import { showImageSaveResult } from './vaultCapture'

const unreachableDelivery = {
  problem: 'unreachable',
  failures: 1,
  nextAttemptAt: statusFixtureNow + 30_000,
} as const
const rejectedTokenIssue = {
  kind: 'credentials-rejected',
  serverOrigin: 'https://violet.example.test',
  at: statusFixtureNow,
} as const
const pausedPassiveCapture = buildPassiveCaptureSettings({ paused: true })

/** Builds metrics with `count` Stream webpages queued today. */
function buildMetricsWithTodayCaptures(count: number) {
  const metrics = emptyExtensionMetrics(statusFixtureNow)
  metrics.today.queued.stream.webpage = count
  return metrics
}

/** Formats an RGBA array from the fake browser as lowercase `#rrggbb`. */
function toHexColor(rgba: readonly number[]): string {
  return `#${rgba
    .slice(0, 3)
    .map((channel) => channel.toString(16).padStart(2, '0'))
    .join('')}`
}

/** Reads the global toolbar badge text, tooltip, and background color from the fake browser. */
async function readGlobalBadge() {
  const [text, title, color] = await Promise.all([
    fakeBrowser.action.getBadgeText({}),
    fakeBrowser.action.getTitle({}),
    fakeBrowser.action.getBadgeBackgroundColor({}),
  ])
  return { text, title, color: toHexColor(color) }
}

/** Reads the per-tab badge text and tooltip for `tabId` from the fake browser. */
async function readTabBadge(tabId: number) {
  const [text, title] = await Promise.all([
    fakeBrowser.action.getBadgeText({ tabId }),
    fakeBrowser.action.getTitle({ tabId }),
  ])
  return { text, title }
}

beforeEach(() => {
  fakeBrowser.reset()
})

afterEach(() => {
  vi.restoreAllMocks()
})

describe('toolbarBadgeViewOf', () => {
  it.each<[string, Partial<ExtensionStatus>, ToolbarBadgeKind, string]>([
    ['a healthy idle pairing', {}, 'quiet', ''],
    ['a fresh unpaired install', { connection: null }, 'quiet', ''],
    ['a rejected token', { connection: null, issue: rejectedTokenIssue }, 'attention', '!'],
    ['a delivery error', { delivery: unreachableDelivery }, 'attention', '!'],
    [
      'a quarantined capture',
      { outbox: buildOutboxSummary({ quarantined: [{ reason: 'invalid', count: 1 }] }) },
      'attention',
      '!',
    ],
    [
      'an outbox full by entries',
      { outbox: buildOutboxSummary({ entryCount: 100 }) },
      'attention',
      '!',
    ],
    [
      'an outbox full by bytes',
      { outbox: buildOutboxSummary({ usedBytes: 10_240 }) },
      'attention',
      '!',
    ],
    ['missing website access while unpaused', { websiteAccess: false }, 'attention', '!'],
    [
      'missing website access while paused',
      { websiteAccess: false, passiveCapture: pausedPassiveCapture },
      'paused',
      '||',
    ],
    ['one pending capture', { outbox: buildOutboxSummary({ pending: 1 }) }, 'pending', '1'],
    ['99 pending captures', { outbox: buildOutboxSummary({ pending: 99 }) }, 'pending', '99'],
    ['100 pending captures', { outbox: buildOutboxSummary({ pending: 100 }) }, 'pending', '99+'],
    ['1,000 pending captures', { outbox: buildOutboxSummary({ pending: 1000 }) }, 'pending', '99+'],
    ['paused capture', { passiveCapture: pausedPassiveCapture }, 'paused', '||'],
    [
      'pending captures while paused',
      { passiveCapture: pausedPassiveCapture, outbox: buildOutboxSummary({ pending: 3 }) },
      'pending',
      '3',
    ],
    [
      'a delivery error with pending captures while paused',
      {
        delivery: unreachableDelivery,
        passiveCapture: pausedPassiveCapture,
        outbox: buildOutboxSummary({ pending: 3 }),
      },
      'attention',
      '!',
    ],
  ])('shows %s as %s', (_label, overrides, kind, text) => {
    expect(toolbarBadgeViewOf(buildExtensionStatus(overrides))).toMatchObject({ kind, text })
  })

  it('colors each badge kind and leaves the quiet badge without a color', () => {
    const colorOf = (overrides: Partial<ExtensionStatus>) =>
      toolbarBadgeViewOf(buildExtensionStatus(overrides)).backgroundColor

    expect(colorOf({ delivery: unreachableDelivery })).toBe('#b91c1c')
    expect(colorOf({ outbox: buildOutboxSummary({ pending: 2 }) })).toBe('#6d28d9')
    expect(colorOf({ passiveCapture: pausedPassiveCapture })).toBe('#525252')
    expect(colorOf({})).toBeNull()
  })

  it('shows the pending count once a delivery error clears with captures still queued', () => {
    const outbox = buildOutboxSummary({ pending: 4 })

    expect(
      toolbarBadgeViewOf(buildExtensionStatus({ outbox, delivery: unreachableDelivery })).text,
    ).toBe('!')
    expect(toolbarBadgeViewOf(buildExtensionStatus({ outbox })).text).toBe('4')
  })

  it('names the highest-priority problem in the attention tooltip', () => {
    const titleOf = (overrides: Partial<ExtensionStatus>) =>
      toolbarBadgeViewOf(buildExtensionStatus(overrides)).title

    expect(
      titleOf({ connection: null, issue: rejectedTokenIssue, delivery: unreachableDelivery }),
    ).toBe(
      'Violet Evergarden: Needs attention. The server rejected this device’s token. Pair again in settings.',
    )
    expect(titleOf({ delivery: unreachableDelivery, websiteAccess: false })).toBe(
      'Violet Evergarden: Needs attention. The server can’t be reached. Captures stay in this browser until it responds.\nToday: 0 captures',
    )
    expect(
      titleOf({
        outbox: buildOutboxSummary({
          quarantined: [
            { reason: 'invalid', count: 1 },
            { reason: 'too-large', count: 2 },
          ],
        }),
      }),
    ).toBe(
      'Violet Evergarden: Needs attention. The server refused 3 captures. Review them in settings.\nToday: 0 captures',
    )
    expect(titleOf({ outbox: buildOutboxSummary({ entryCount: 100 }) })).toBe(
      'Violet Evergarden: Needs attention. The outbox is full. Send or discard queued captures in settings.\nToday: 0 captures',
    )
    expect(titleOf({ websiteAccess: false })).toBe(
      'Violet Evergarden: Needs attention. Passive capture needs access to websites. Allow it to start capturing.\nToday: 0 captures',
    )
  })

  it("summarizes pending, paused, and healthy states with today's capture total", () => {
    const metrics = buildMetricsWithTodayCaptures(5)
    const titleOf = (overrides: Partial<ExtensionStatus>) =>
      toolbarBadgeViewOf(buildExtensionStatus({ metrics, ...overrides })).title

    expect(titleOf({ outbox: buildOutboxSummary({ pending: 120 }) })).toBe(
      'Violet Evergarden: 120 captures waiting to send.\nToday: 5 captures',
    )
    expect(
      titleOf({
        outbox: buildOutboxSummary({ pending: 1 }),
        passiveCapture: pausedPassiveCapture,
      }),
    ).toBe(
      'Violet Evergarden: 1 capture waiting to send.\nPassive capture is paused.\nToday: 5 captures',
    )
    expect(titleOf({ passiveCapture: pausedPassiveCapture })).toBe(
      'Violet Evergarden: Passive capture is paused.\nToday: 5 captures',
    )
    expect(titleOf({})).toBe('Violet Evergarden: Synced.\nToday: 5 captures')
    expect(titleOf({ metrics: buildMetricsWithTodayCaptures(1) })).toBe(
      'Violet Evergarden: Synced.\nToday: 1 capture',
    )
  })

  it("leaves out today's total on an unpaired install until a capture is recorded", () => {
    expect(toolbarBadgeViewOf(buildExtensionStatus({ connection: null })).title).toBe(
      'Violet Evergarden: Not connected.',
    )
    expect(
      toolbarBadgeViewOf(
        buildExtensionStatus({ connection: null, metrics: buildMetricsWithTodayCaptures(2) }),
      ).title,
    ).toBe('Violet Evergarden: Not connected.\nToday: 2 captures')
  })
})

describe('ToolbarBadge', () => {
  it('draws the global badge, color, and tooltip', async () => {
    const badge = new ToolbarBadge()

    await badge.update(buildExtensionStatus({ outbox: buildOutboxSummary({ pending: 250 }) }))

    expect(await readGlobalBadge()).toEqual({
      text: '99+',
      title: 'Violet Evergarden: 250 captures waiting to send.\nToday: 0 captures',
      color: toolbarBadgeColors.pending,
    })
    expect(await fakeBrowser.action.getBadgeTextColor({})).toBe(toolbarBadgeColors.text)
  })

  it('clears the badge text when the extension becomes healthy again', async () => {
    const badge = new ToolbarBadge()
    await badge.update(buildExtensionStatus({ delivery: unreachableDelivery }))

    await badge.update(buildExtensionStatus())

    expect(await readGlobalBadge()).toMatchObject({
      text: '',
      title: 'Violet Evergarden: Synced.\nToday: 0 captures',
    })
  })

  it('keeps per-tab image-save badges while the global badge changes', async () => {
    await showImageSaveResult(7, { ok: true, withScreenshot: false })
    await showImageSaveResult(8, { ok: false, problem: 'outbox-full' })
    const savedTab = await readTabBadge(7)
    const failedTab = await readTabBadge(8)
    const badge = new ToolbarBadge()

    await badge.update(buildExtensionStatus({ delivery: unreachableDelivery }))
    await badge.update(buildExtensionStatus({ outbox: buildOutboxSummary({ pending: 3 }) }))
    await badge.update(buildExtensionStatus())

    expect(savedTab).toEqual({ text: '✓', title: 'Violet Evergarden: image queued for Vault' })
    expect(failedTab.text).toBe('!')
    expect(await readTabBadge(7)).toEqual(savedTab)
    expect(await readTabBadge(8)).toEqual(failedTab)
    expect((await readGlobalBadge()).text).toBe('')
  })

  it('applies updates in call order when an earlier browser call is slow', async () => {
    const badge = new ToolbarBadge()
    const setBadgeText = fakeBrowser.action.setBadgeText.bind(fakeBrowser.action)
    const firstWrite = Promise.withResolvers<void>()
    vi.spyOn(fakeBrowser.action, 'setBadgeText').mockImplementationOnce(async (details) => {
      await firstWrite.promise
      await setBadgeText(details)
    })

    const first = badge.update(buildExtensionStatus({ delivery: unreachableDelivery }))
    const second = badge.update(buildExtensionStatus({ passiveCapture: pausedPassiveCapture }))
    firstWrite.resolve()
    await Promise.all([first, second])

    expect(await readGlobalBadge()).toMatchObject({
      text: '||',
      color: toolbarBadgeColors.paused,
    })
  })

  it('never rejects on a browser failure and redraws on the next update', async () => {
    const badge = new ToolbarBadge()
    vi.spyOn(fakeBrowser.action, 'setBadgeText').mockRejectedValueOnce(new Error('No toolbar'))
    const status = buildExtensionStatus({ delivery: unreachableDelivery })

    await expect(badge.update(status)).resolves.toBeUndefined()
    expect((await readGlobalBadge()).text).toBe('')

    await badge.update(status)

    expect((await readGlobalBadge()).text).toBe('!')
  })
})

describe('toolbar badge in the background service', () => {
  let harness: BackgroundHarness

  beforeEach(() => {
    harness = new BackgroundHarness()
    harness.grantWebsiteAccess()
  })

  /** Starts a paired background service whose initial outbox drain and badge draw have settled. */
  async function startPairedService(options?: Parameters<BackgroundHarness['start']>[0]) {
    const started = await harness.start(options)
    await harness.pair(started.service)
    await started.service.resume()
    await started.service.refreshBadge()
    return started
  }

  it('stays quiet on a fresh install and after pairing while healthy', async () => {
    const { service } = await harness.start()

    await service.handleStartup()
    expect(await readGlobalBadge()).toMatchObject({
      text: '',
      title: 'Violet Evergarden: Not connected.',
    })

    await harness.pair(service)
    await service.resume()
    await service.refreshBadge()

    expect(await readGlobalBadge()).toMatchObject({
      text: '',
      title: 'Violet Evergarden: Synced.\nToday: 0 captures',
    })
  })

  it("shows a queued capture while it uploads, then goes quiet with today's total", async () => {
    const { service } = await startPairedService()
    const duringUpload: Array<Awaited<ReturnType<typeof readGlobalBadge>>> = []
    harness.server.duringCapture = async () => {
      await service.refreshBadge()
      duringUpload.push(await readGlobalBadge())
    }

    await service.queueCapture(webpageCapture(1))
    await service.resume()
    await service.refreshBadge()

    expect(duringUpload).toEqual([
      {
        text: '1',
        title: 'Violet Evergarden: 1 capture waiting to send.\nToday: 1 capture',
        color: toolbarBadgeColors.pending,
      },
    ])
    expect(await readGlobalBadge()).toMatchObject({
      text: '',
      title: 'Violet Evergarden: Synced.\nToday: 1 capture',
    })
  })

  it('moves from pending to a delivery error and back to quiet once delivery recovers', async () => {
    const { service, outbox } = await startPairedService()
    await harness.enqueueOutbox(outbox, webpageCapture(1))
    await harness.enqueueOutbox(outbox, webpageCapture(2))

    await service.refreshBadge()
    expect(await readGlobalBadge()).toMatchObject({
      text: '2',
      color: toolbarBadgeColors.pending,
    })

    harness.server.captureMode = 'offline'
    await service.deliverNow()
    await service.refreshBadge()
    expect(await readGlobalBadge()).toEqual({
      text: '!',
      title:
        'Violet Evergarden: Needs attention. The server can’t be reached. Captures stay in this browser until it responds.\nToday: 0 captures',
      color: toolbarBadgeColors.attention,
    })

    harness.server.captureMode = 'online'
    await service.handleRequest({ type: 'outbox/deliver' })

    expect((await readGlobalBadge()).text).toBe('')
  })

  it('redraws from delivery callbacks when a retry alarm delivers the queue', async () => {
    const { service } = await startPairedService()
    harness.server.captureMode = 'offline'
    await service.queueCapture(webpageCapture(1))
    await service.resume()
    await service.refreshBadge()
    expect((await readGlobalBadge()).text).toBe('!')

    harness.server.captureMode = 'online'
    const [alarm] = await fakeBrowser.alarms.getAll()
    harness.now = alarm?.scheduledTime ?? harness.now
    await service.handleAlarm(alarm?.name ?? '')

    expect((await readGlobalBadge()).text).toBe('')
    expect(harness.server.acceptedCaptures).toHaveLength(1)
  })

  it('caps a long offline queue at 99+', async () => {
    const { service, outbox } = await startPairedService({
      outboxLimits: { maxEntries: 200, maxEntryBytes: 10_000, maxTotalBytes: 10_000_000 },
    })
    for (let index = 1; index <= 100; index += 1) {
      await harness.enqueueOutbox(outbox, webpageCapture(index))
    }

    await service.refreshBadge()

    expect(await readGlobalBadge()).toMatchObject({
      text: '99+',
      title: 'Violet Evergarden: 100 captures waiting to send.\nToday: 0 captures',
    })
  })

  it('flags a quarantined capture until the owner discards it', async () => {
    const { service } = await startPairedService()
    harness.server.captureStatusByPath.set('/api/ingest/image', 400)

    await service.queueCapture(imageCapture(1))
    await service.resume()
    await service.refreshBadge()
    expect(await readGlobalBadge()).toMatchObject({
      text: '!',
      title:
        'Violet Evergarden: Needs attention. The server refused 1 capture. Review them in settings.\nToday: 1 capture',
    })

    await service.handleRequest({ type: 'outbox/discard-quarantined' })

    expect(await readGlobalBadge()).toMatchObject({
      text: '',
      title: 'Violet Evergarden: Synced.\nToday: 1 capture',
    })
  })

  it('flags a rejected Device Token', async () => {
    const { service } = await startPairedService()
    harness.server.revoke(fixtureDeviceToken)

    await service.queueCapture(webpageCapture(1))
    await service.resume()
    await service.refreshBadge()

    expect(await readGlobalBadge()).toMatchObject({
      text: '!',
      title:
        'Violet Evergarden: Needs attention. The server rejected this device’s token. Pair again in settings.\nToday: 1 capture',
    })
  })

  it('flags a full outbox when a capture is dropped locally', async () => {
    const { service } = await startPairedService({
      outboxLimits: { maxEntries: 1, maxEntryBytes: 10_000, maxTotalBytes: 10_000_000 },
    })
    // Hold the first upload in flight so the outbox stays full when the second capture arrives.
    const uploadStarted = Promise.withResolvers<void>()
    const releaseUpload = Promise.withResolvers<void>()
    harness.server.duringCapture = async () => {
      uploadStarted.resolve()
      await releaseUpload.promise
    }
    await service.queueCapture(webpageCapture(1))
    await uploadStarted.promise

    const dropped = await service.queueCapture(webpageCapture(2))
    await service.refreshBadge()

    expect(dropped).toMatchObject({ ok: false, reason: 'full' })
    expect(await readGlobalBadge()).toMatchObject({
      text: '!',
      title:
        'Violet Evergarden: Needs attention. The outbox is full. Send or discard queued captures in settings.\nToday: 1 capture',
    })
    releaseUpload.resolve()
    await service.resume()
    await service.refreshBadge()
    expect((await readGlobalBadge()).text).toBe('')
  })

  it('shows the paused badge while the owner pauses passive capture', async () => {
    const { service } = await startPairedService()

    await service.handleRequest({ type: 'passive/set-paused', paused: true })
    expect(await readGlobalBadge()).toEqual({
      text: '||',
      title: 'Violet Evergarden: Passive capture is paused.\nToday: 0 captures',
      color: toolbarBadgeColors.paused,
    })

    await service.handleRequest({ type: 'passive/set-paused', paused: false })
    expect((await readGlobalBadge()).text).toBe('')
  })

  it('follows website access as the owner grants and removes it', async () => {
    harness.grantedOrigins.delete('http://*/*')
    harness.grantedOrigins.delete('https://*/*')
    const { service } = await startPairedService()
    expect(await readGlobalBadge()).toMatchObject({
      text: '!',
      title:
        'Violet Evergarden: Needs attention. Passive capture needs access to websites. Allow it to start capturing.\nToday: 0 captures',
    })

    harness.grantWebsiteAccess()
    await service.handlePermissionsAdded()
    expect((await readGlobalBadge()).text).toBe('')

    harness.grantedOrigins.delete('https://*/*')
    await service.handlePermissionsRemoved()
    expect((await readGlobalBadge()).text).toBe('!')
  })

  it('redraws the badge on startup from what the outbox already holds', async () => {
    const first = await startPairedService()
    harness.server.captureMode = 'offline'
    await first.service.queueCapture(webpageCapture(1))
    await first.service.resume()
    await first.service.refreshBadge()
    first.outbox.close()
    // Simulate browser restart clearing transient global badge and tooltip state.
    await fakeBrowser.action.setBadgeText({ text: '' })
    await fakeBrowser.action.setTitle({ title: '' })

    const second = await harness.start()
    await second.service.handleStartup()

    expect(await readGlobalBadge()).toMatchObject({
      text: '!',
      title:
        'Violet Evergarden: Needs attention. The server can’t be reached. Captures stay in this browser until it responds.\nToday: 1 capture',
    })
  })

  it('leaves per-tab image-save badges alone through background state changes', async () => {
    const { service } = await startPairedService()
    await showImageSaveResult(3, { ok: true, withScreenshot: false })
    const savedTab = await readTabBadge(3)

    harness.server.captureMode = 'offline'
    await service.queueCapture(webpageCapture(1))
    await service.resume()
    await service.refreshBadge()
    expect((await readGlobalBadge()).text).toBe('!')
    expect(await readTabBadge(3)).toEqual(savedTab)

    harness.server.captureMode = 'online'
    await service.handleRequest({ type: 'outbox/deliver' })
    await service.handleRequest({ type: 'passive/set-paused', paused: true })

    expect((await readGlobalBadge()).text).toBe('||')
    expect(await readTabBadge(3)).toEqual({
      text: '✓',
      title: 'Violet Evergarden: image queued for Vault',
    })
  })
})
