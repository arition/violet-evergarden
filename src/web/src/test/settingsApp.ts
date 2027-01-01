import type { DOMWrapper, VueWrapper } from '@vue/test-utils'
import type { ProviderSettingsView, TelegramBotSettingsView } from '@/lib/settingsApi'
import { sessionActive, stubAuthApi } from '@/test/authApp'
import type { StubRoutes } from '@/test/authApp'
import { buttonNamed, openDialog } from '@/test/libraryApp'

/** Route of the AI provider settings. */
export const providerPath = '/api/auth/deep-enrichment/settings'

/** Route of the Telegram bot settings. */
export const telegramSettingsPath = '/api/auth/telegram/settings'

/** Provider settings with nothing configured, managed by the deployment unless overridden. */
export function providerView(overrides: Partial<ProviderSettingsView> = {}): ProviderSettingsView {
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

/** Telegram bot settings for a running deployment-managed bot unless overridden. */
export function telegramView(
  overrides: Partial<TelegramBotSettingsView> = {},
): TelegramBotSettingsView {
  return {
    management: 'Deployment',
    status: 'Running',
    canStoreBotToken: false,
    hasBotToken: true,
    botUsername: null,
    isPaired: true,
    ownerDisplayName: null,
    ownerPairedAt: null,
    pairingExpiresAt: null,
    signedLinksEnabled: true,
    ...overrides,
  }
}

/** Stubs every route the settings screen reads, letting a test replace any of them. */
export function stubSettings(routes: StubRoutes) {
  return stubAuthApi({
    'GET /api/auth/session': sessionActive,
    'GET /api/settings': {
      status: 200,
      json: { streamTtlDays: 30, visualSnapshotsEnabled: false },
    },
    [`GET ${providerPath}`]: { status: 200, json: providerView() },
    [`GET ${telegramSettingsPath}`]: { status: 200, json: telegramView() },
    'GET /api/auth/devices': { status: 200, json: [] },
    ...routes,
  })
}

/** Finds the control a visible label names. */
export function controlLabelled(wrapper: VueWrapper, text: string) {
  const label = wrapper.findAll('label').find((candidate) => candidate.text().trim() === text)
  const id = label?.attributes('for')
  if (id === undefined) throw new Error(`No label named ${text}`)
  return wrapper.get<HTMLInputElement>(`[id="${id}"]`)
}

/** Finds the settings section with this heading. */
export function sectionNamed(wrapper: VueWrapper, heading: string) {
  const section = wrapper
    .findAll('section')
    .find((candidate) => candidate.find('h2').exists() && candidate.get('h2').text() === heading)
  if (section === undefined) throw new Error(`No section named ${heading}`)
  return section
}

/** Finds an exact-match button inside the open confirmation dialog. */
export function dialogButton(name: string): DOMWrapper<HTMLButtonElement> {
  return buttonNamed(openDialog('alertdialog'), name, { exact: true })
}
