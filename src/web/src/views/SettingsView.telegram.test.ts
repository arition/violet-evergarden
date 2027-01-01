import { flushPromises } from '@vue/test-utils'
import type { VueWrapper } from '@vue/test-utils'
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import type { TelegramBotSettingsView, TelegramPairingChallenge } from '@/lib/settingsApi'
import { mountAppAt, sessionActive, sessionMissing, stubSecureContext } from '@/test/authApp'
import { buttonNamed, linkStartingWith, openDialog, requestsTo } from '@/test/libraryApp'
import {
  controlLabelled,
  dialogButton,
  sectionNamed,
  stubSettings,
  telegramSettingsPath,
  telegramView,
} from '@/test/settingsApp'

const tokenPath = '/api/auth/telegram/token'
const pairingPath = '/api/auth/telegram/pairing'
const ownerPath = '/api/auth/telegram/owner'
const botToken = '123456789:AAsynthetic-fixture_token'
const pairingCode = 'synthetic-pairing-code_0123456789abcdefghijk'

/** Owner-managed settings with key storage and no bot, unless overridden. */
function ownerView(overrides: Partial<TelegramBotSettingsView> = {}): TelegramBotSettingsView {
  return telegramView({
    management: 'Owner',
    status: 'Off',
    canStoreBotToken: true,
    hasBotToken: false,
    isPaired: false,
    ...overrides,
  })
}

/** A saved bot that no Telegram account is paired with yet. */
const awaitingView = ownerView({
  status: 'AwaitingPairing',
  hasBotToken: true,
  botUsername: 'violet_test_bot',
})

/** A saved bot paired with the owner's Telegram account. */
const pairedView = ownerView({
  status: 'Running',
  hasBotToken: true,
  botUsername: 'violet_test_bot',
  isPaired: true,
  ownerDisplayName: '@violet_owner',
  ownerPairedAt: '2026-03-02T09:00:00Z',
})

/** Builds a pairing challenge fixture expiring at `expiresAt`. */
function pairingChallengeAt(expiresAt: string): TelegramPairingChallenge {
  return {
    code: pairingCode,
    deepLink: `https://t.me/violet_test_bot?start=${pairingCode}`,
    expiresAt,
    settings: { ...awaitingView, pairingExpiresAt: expiresAt },
  }
}

/** Finds the Telegram bot section on the settings page. */
function telegramSection(wrapper: VueWrapper) {
  return sectionNamed(wrapper, 'Telegram bot')
}

describe('SettingsView Telegram bot', () => {
  beforeEach(() => stubSecureContext())
  afterEach(() => {
    vi.useRealTimers()
    vi.unstubAllGlobals()
    document.body.innerHTML = ''
  })

  it('shows a deployment-managed bot read-only with the usage guide', async () => {
    const { requests } = stubSettings({
      [`GET ${telegramSettingsPath}`]: {
        status: 200,
        json: telegramView({ botUsername: 'deployed_bot', signedLinksEnabled: false }),
      },
    })
    const { wrapper } = await mountAppAt('/settings')
    await flushPromises()

    const section = telegramSection(wrapper)
    expect(section.text()).toContain('Running')
    expect(section.text()).toContain('@deployed_bot')
    expect(section.text()).toContain('deployment configuration manages this bot')
    expect(section.find('input').exists()).toBe(false)
    expect(section.findAll('button').map((button) => button.text())).toEqual([])

    expect(section.text()).toContain('Using the bot')
    expect(section.text()).toContain('/search <query>')
    expect(section.text()).toContain('/similar')
    expect(section.text()).toContain('uncompressed')
    for (const label of [
      'Open Original',
      'View Snapshot',
      'View Image',
      'Find Similar',
      'Add Tag',
      'Delete',
    ]) {
      expect(section.text()).toContain(label)
    }
    expect(section.text()).toContain(
      'View Snapshot and View Image buttons stay hidden until the operator sets SignedLinks__SigningKey',
    )
    expect(requests.filter((request) => request.path.startsWith('/api/auth/telegram/'))).toEqual([
      expect.objectContaining({ method: 'GET', path: telegramSettingsPath }),
    ])
  })

  it('leaves out the signed-link hint when the server signs links', async () => {
    stubSettings({})
    const { wrapper } = await mountAppAt('/settings')
    await flushPromises()

    const section = telegramSection(wrapper)
    expect(section.text()).toContain('View Snapshot')
    expect(section.text()).not.toContain('SignedLinks__SigningKey')
  })

  it('explains a conflicting server configuration and offers no controls', async () => {
    stubSettings({
      [`GET ${telegramSettingsPath}`]: {
        status: 200,
        json: telegramView({ management: 'Unavailable', status: 'Blocked', isPaired: false }),
      },
    })
    const { wrapper } = await mountAppAt('/settings')
    await flushPromises()

    const section = telegramSection(wrapper)
    expect(section.text()).toContain('Blocked')
    expect(section.get('[role="alert"]').text()).toContain('TelegramBot__Token')
    expect(section.get('[role="alert"]').text()).toContain('TelegramBot__OwnerUserId')
    expect(section.get('[role="alert"]').text()).toContain(
      'TelegramBot__OwnerSettings__KeyDirectory',
    )
    expect(section.findAll('button')).toHaveLength(0)
    expect(section.text()).not.toContain('Using the bot')
  })

  it('asks the operator for key storage before a token can be entered', async () => {
    stubSettings({
      [`GET ${telegramSettingsPath}`]: {
        status: 200,
        json: ownerView({ canStoreBotToken: false }),
      },
    })
    const { wrapper } = await mountAppAt('/settings')
    await flushPromises()

    const section = telegramSection(wrapper)
    expect(section.get('[role="alert"]').text()).toContain(
      'TelegramBot__OwnerSettings__KeyDirectory',
    )
    expect(section.get('[role="alert"]').text()).toContain('TelegramBot__ApiBaseUrl')
    expect(section.find('input').exists()).toBe(false)
    expect(section.findAll('button').some((button) => button.text() === 'Save Bot Token')).toBe(
      false,
    )
    expect(section.text()).toContain('Using the bot')
  })

  it('walks through BotFather and saves a token without showing it again', async () => {
    const { requests } = stubSettings({
      [`GET ${telegramSettingsPath}`]: { status: 200, json: ownerView() },
      [`PUT ${tokenPath}`]: [
        {
          status: 409,
          json: { detail: 'This bot has an active webhook. Remove it in the other service first.' },
        },
        { status: 200, json: awaitingView },
      ],
    })
    const { wrapper } = await mountAppAt('/settings')
    await flushPromises()

    const section = telegramSection(wrapper)
    expect(section.text()).toContain('Off')
    expect(section.text()).toContain('/newbot')
    expect(section.text()).toContain('/setjoingroups')
    expect(section.text()).toContain('inline mode off')
    const field = controlLabelled(wrapper, 'Bot token')
    expect(field.attributes('type')).toBe('password')

    await field.setValue('not a token')
    await section.get('form').trigger('submit')
    await flushPromises()
    expect(section.text()).toContain('That doesn’t look like a bot token.')
    expect(field.attributes('aria-invalid')).toBe('true')
    expect(document.activeElement).toBe(field.element)
    expect(requestsTo(requests, 'PUT', tokenPath)).toEqual([])

    await field.setValue(botToken)
    await section.get('form').trigger('submit')
    await flushPromises()
    expect(section.text()).toContain('This bot has an active webhook.')

    await section.get('form').trigger('submit')
    await flushPromises()
    expect(requestsTo(requests, 'PUT', tokenPath).map((request) => request.body)).toEqual([
      { token: botToken },
      { token: botToken },
    ])
    await vi.waitFor(() => expect(section.find('input').exists()).toBe(false))
    expect(section.text()).toContain('Token saved for @violet_test_bot.')
    expect(section.text()).toContain('Awaiting pairing')
    expect(buttonNamed(section, 'Start Pairing').exists()).toBe(true)
    expect(wrapper.html()).not.toContain(botToken)
  })

  it('pairs through the deep link and switches to running once Telegram confirms', async () => {
    vi.useFakeTimers({
      toFake: ['setTimeout', 'clearTimeout', 'setInterval', 'clearInterval', 'Date'],
    })
    vi.setSystemTime(new Date('2026-03-02T09:00:00Z'))
    const challenge = pairingChallengeAt('2026-03-02T09:05:00Z')
    const { requests } = stubSettings({
      [`GET ${telegramSettingsPath}`]: [
        { status: 200, json: awaitingView },
        { status: 200, json: challenge.settings },
        { status: 200, json: pairedView },
      ],
      [`POST ${pairingPath}`]: { status: 200, json: challenge },
    })
    const writeText = vi.fn<(text: string) => Promise<void>>(async () => {})
    Object.defineProperty(navigator, 'clipboard', { value: { writeText }, configurable: true })
    try {
      const { wrapper } = await mountAppAt('/settings')
      await flushPromises()
      const section = telegramSection(wrapper)
      expect(section.text()).toContain('@violet_test_bot')

      await buttonNamed(section, 'Start Pairing').trigger('click')
      await vi.waitFor(() => expect(section.text()).toContain('Open @violet_test_bot in Telegram'))

      const link = linkStartingWith(section, 'Open @violet_test_bot in Telegram')
      expect(link.attributes('href')).toBe(challenge.deepLink)
      expect(link.attributes('target')).toBe('_blank')
      expect(link.attributes('rel')).toBe('noopener noreferrer')
      expect(section.text()).toContain(`/start ${pairingCode}`)
      expect(section.text()).toContain('expires in 5:00.')

      await section.get('button[aria-label="Copy Pairing command"]').trigger('click')
      await flushPromises()
      expect(writeText).toHaveBeenCalledWith(`/start ${pairingCode}`)
      expect(section.text()).toContain('Copied')

      await vi.advanceTimersByTimeAsync(2_500)
      expect(section.text()).toMatch(/expires in 4:5\d\./)
      expect(section.text()).toContain('Awaiting pairing')

      await vi.advanceTimersByTimeAsync(2_500)
      await vi.waitFor(() => expect(section.text()).toContain('Paired with @violet_owner.'))
      expect(section.text()).toContain('Running')
      expect(section.text()).not.toContain(pairingCode)
      expect(buttonNamed(section, 'Unpair Account').exists()).toBe(true)

      const polls = requestsTo(requests, 'GET', telegramSettingsPath).length
      await vi.advanceTimersByTimeAsync(10_000)
      expect(requestsTo(requests, 'GET', telegramSettingsPath)).toHaveLength(polls)
      expect(requestsTo(requests, 'POST', pairingPath)).toHaveLength(1)
    } finally {
      Reflect.deleteProperty(navigator, 'clipboard')
    }
  })

  it('stops waiting when the pairing code expires or is cancelled', async () => {
    vi.useFakeTimers({
      toFake: ['setTimeout', 'clearTimeout', 'setInterval', 'clearInterval', 'Date'],
    })
    vi.setSystemTime(new Date('2026-03-02T09:00:00Z'))
    let activeExpiresAt: string | null = null
    const { requests } = stubSettings({
      [`GET ${telegramSettingsPath}`]: () => ({
        status: 200,
        json: {
          ...awaitingView,
          pairingExpiresAt:
            activeExpiresAt !== null && Date.parse(activeExpiresAt) > Date.now()
              ? activeExpiresAt
              : null,
        },
      }),
      [`POST ${pairingPath}`]: () => {
        activeExpiresAt = new Date(Date.now() + 5 * 60_000).toISOString()
        return { status: 200, json: pairingChallengeAt(activeExpiresAt) }
      },
      [`DELETE ${pairingPath}`]: () => {
        activeExpiresAt = null
        return { status: 200, json: awaitingView }
      },
    })
    const { wrapper } = await mountAppAt('/settings')
    await flushPromises()
    const section = telegramSection(wrapper)

    await buttonNamed(section, 'Start Pairing').trigger('click')
    await vi.waitFor(() => expect(section.text()).toContain(`/start ${pairingCode}`))
    await vi.advanceTimersByTimeAsync(5 * 60_000)
    await vi.waitFor(() => expect(section.text()).toContain('The pairing code expired.'))
    expect(section.text()).not.toContain(pairingCode)
    const polls = requestsTo(requests, 'GET', telegramSettingsPath).length
    await vi.advanceTimersByTimeAsync(10_000)
    expect(requestsTo(requests, 'GET', telegramSettingsPath)).toHaveLength(polls)

    await buttonNamed(section, 'Start Pairing').trigger('click')
    await vi.waitFor(() => expect(section.text()).toContain(`/start ${pairingCode}`))
    await buttonNamed(section, 'Cancel', { exact: true }).trigger('click')
    await vi.waitFor(() => expect(section.text()).toContain('Pairing cancelled.'))
    expect(section.text()).not.toContain(pairingCode)
    expect(requestsTo(requests, 'DELETE', pairingPath)).toHaveLength(1)
  })

  it('rotates the token, unpairs the account and removes the bot', async () => {
    const { requests } = stubSettings({
      [`GET ${telegramSettingsPath}`]: { status: 200, json: pairedView },
      [`PUT ${tokenPath}`]: { status: 200, json: pairedView },
      [`DELETE ${ownerPath}`]: { status: 200, json: awaitingView },
      [`DELETE ${tokenPath}`]: { status: 200, json: ownerView() },
    })
    const { wrapper } = await mountAppAt('/settings')
    await flushPromises()
    const section = telegramSection(wrapper)
    expect(section.text()).toContain('Running')
    expect(section.text()).toContain('@violet_test_bot')
    expect(section.text()).toContain('@violet_owner')
    expect(section.text()).toContain('Paired ')
    expect(section.find('input').exists()).toBe(false)

    const rotate = buttonNamed(section, 'Rotate Token')
    expect(rotate.attributes('aria-expanded')).toBe('false')
    await rotate.trigger('click')
    await flushPromises()
    expect(rotate.attributes('aria-expanded')).toBe('true')
    const field = controlLabelled(wrapper, 'New bot token')
    expect(document.activeElement).toBe(field.element)
    await field.setValue(botToken)
    await section.get('form').trigger('submit')
    await flushPromises()
    expect(requestsTo(requests, 'PUT', tokenPath).map((request) => request.body)).toEqual([
      { token: botToken },
    ])
    expect(section.text()).toContain('New token saved for @violet_test_bot.')
    expect(wrapper.html()).not.toContain(botToken)

    await buttonNamed(section, 'Unpair Account').trigger('click')
    await flushPromises()
    expect(openDialog('alertdialog').text()).toContain('Unpair @violet_owner?')
    await dialogButton('Unpair Account').trigger('click')
    await vi.waitFor(() => expect(section.text()).toContain('The Telegram account was unpaired.'))
    expect(requestsTo(requests, 'DELETE', ownerPath)).toHaveLength(1)
    expect(section.text()).toContain('Awaiting pairing')
    expect(buttonNamed(section, 'Start Pairing').exists()).toBe(true)

    await buttonNamed(section, 'Remove Bot').trigger('click')
    await flushPromises()
    await dialogButton('Keep Bot').trigger('click')
    await flushPromises()
    expect(requestsTo(requests, 'DELETE', tokenPath)).toEqual([])

    await buttonNamed(section, 'Remove Bot').trigger('click')
    await flushPromises()
    await dialogButton('Remove Bot').trigger('click')
    await vi.waitFor(() => expect(section.text()).toContain('The bot was removed.'))
    expect(requestsTo(requests, 'DELETE', tokenPath)).toHaveLength(1)
    expect(section.text()).toContain('/newbot')
    expect(controlLabelled(wrapper, 'Bot token').attributes('type')).toBe('password')
  })

  it('returns to sign-in when the session ended while saving a token', async () => {
    stubSettings({
      'GET /api/auth/session': [sessionActive, sessionMissing],
      [`GET ${telegramSettingsPath}`]: { status: 200, json: ownerView() },
      [`PUT ${tokenPath}`]: { status: 401 },
    })
    const { wrapper, router } = await mountAppAt('/settings')
    await flushPromises()

    await controlLabelled(wrapper, 'Bot token').setValue(botToken)
    await telegramSection(wrapper).get('form').trigger('submit')
    await vi.waitFor(() => expect(router.currentRoute.value.name).toBe('login'))
    expect(router.currentRoute.value.query).toEqual({ next: '/settings' })
  })
})
