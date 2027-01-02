import { callAuthApi } from '@/lib/authApi'
import { callOwnerApi } from '@/lib/ownerApi'
import type { OwnerApiResponse } from '@/lib/ownerApi'

/** Shortest Stream retention `PUT /api/settings` accepts, in days. */
export const minStreamTtlDays = 1

/** Longest Stream retention `PUT /api/settings` accepts, in days (about ten years). */
export const maxStreamTtlDays = 3650

/** The owner's capture settings from `GET /api/settings`. */
export interface CaptureSettings {
  /** Days a Stream capture is kept after its latest capture. */
  streamTtlDays: number
  /** Whether Vault webpage saves must include a full-page screenshot. */
  visualSnapshotsEnabled: boolean
}

/** Reads the capture settings, with server defaults filled in. */
export function readCaptureSettings(): Promise<OwnerApiResponse<CaptureSettings>> {
  return callOwnerApi<CaptureSettings>('/api/settings')
}

/**
 * Replaces both capture settings. `200` returns the stored values. A new retention applies to
 * Stream captures made afterwards; items already captured keep their expiry.
 */
export function saveCaptureSettings(
  settings: CaptureSettings,
): Promise<OwnerApiResponse<CaptureSettings>> {
  return callOwnerApi<CaptureSettings>('/api/settings', { method: 'PUT', json: settings })
}

/** Where the server takes AI provider settings from. */
export type ProviderManagement = 'Deployment' | 'Owner' | 'Unavailable'

/** Whether the configured providers are running on the server. */
export type ProviderStatus = 'Off' | 'Active' | 'Inactive' | 'Blocked'

/** One configured provider. The server reports only whether it holds a key, never the key. */
export interface ProviderView {
  /** Canonical base URL in owner mode, or the provider origin without path segments in deployment mode. */
  baseUrl: string
  model: string
  /** Embedding vector length; `null` for vision. */
  dimensions: number | null
  /** Whether embedding requests include `dimensions`; `null` for vision. */
  sendDimensions: boolean | null
  hasApiKey: boolean
}

/** `GET /api/auth/deep-enrichment/settings`. */
export interface ProviderSettingsView {
  management: ProviderManagement
  status: ProviderStatus
  revision: number | null
  lastRebuildAt: string | null
  /** Whether the owner can enter API keys; false in deployment mode or when the server can't write its key ring. */
  canStoreApiKeys: boolean
  vision: ProviderView | null
  embeddings: ProviderView | null
  /** Whether search sends the owner's query text to the embedding provider. */
  sendsSearchQueries: boolean
}

/** What to do with a provider's stored API key when saving. */
export type ApiKeyAction = 'keep' | 'replace' | 'clear'

/** One provider choice sent to `PUT /api/auth/deep-enrichment/settings`. */
export interface ProviderInput {
  baseUrl: string
  model: string
  apiKeyAction: ApiKeyAction
  /** Sent only with `replace`. */
  apiKey?: string
  /** Embeddings only. */
  dimensions?: number
  /** Embeddings only. */
  sendDimensions?: boolean
}

/** Payload sent to `PUT /api/auth/deep-enrichment/settings`. */
export interface ProviderSettingsInput {
  vision: ProviderInput | null
  embeddings: ProviderInput | null
  /**
   * Whether search sends the owner's query text to the embedding provider. The server stores
   * `false` when `embeddings` is `null`. Changing only this flag never re-indexes Vault.
   */
  sendsSearchQueries?: boolean
}

/** Largest embedding dimension the server accepts. */
export const maxEmbeddingDimensions = 4096

/** Longest provider base URL the server accepts, in characters. */
export const maxProviderBaseUrlLength = 2048

/** Longest provider model name the server accepts, in characters. */
export const maxProviderModelLength = 256

/** Longest provider API key the server accepts, in characters. */
export const maxProviderApiKeyLength = 1024

// Whitespace, C0/C1 control characters, and backslashes, which the server refuses in a base URL.
const unsafeBaseUrlCharacters = /[\s\p{Cc}\\]/u

type ProviderBaseUrlParseResult =
  | { canonicalUrl: string; error: null }
  | { canonicalUrl: null; error: string }

/** Validates a provider base URL once and computes the canonical form the server stores. */
function parseProviderBaseUrl(value: string): ProviderBaseUrlParseResult {
  if (value === '') {
    return {
      canonicalUrl: null,
      error: 'Enter the API base URL, such as https://api.openai.com/v1.',
    }
  }
  if (value.length > maxProviderBaseUrlLength) {
    return { canonicalUrl: null, error: 'Use an address of at most 2,048 characters.' }
  }
  if (unsafeBaseUrlCharacters.test(value)) {
    return { canonicalUrl: null, error: 'Remove spaces and backslashes from the address.' }
  }
  if (!/^https?:\/\//i.test(value)) {
    return {
      canonicalUrl: null,
      error: 'Enter a full address that starts with https:// or http://.',
    }
  }
  let url: URL
  try {
    url = new URL(value)
  } catch {
    return {
      canonicalUrl: null,
      error: 'Enter a full address that starts with https:// or http://.',
    }
  }
  const hostname = url.hostname.replace(/\.+$/, '')
  if (hostname === '') {
    return {
      canonicalUrl: null,
      error: 'Enter a full address that starts with https:// or http://.',
    }
  }
  // `URL` drops an empty user name (`http://@host`), so inspect the raw authority for `@` too.
  const authority = value.slice(value.indexOf('//') + 2).split(/[/?#]/, 1)[0] ?? ''
  if (url.username !== '' || url.password !== '' || authority.includes('@')) {
    return {
      canonicalUrl: null,
      error: 'Remove the user name or password from the address. Put a key in the API key field.',
    }
  }
  // Even a bare `?` or `#` is empty in `url.search` and `url.hash`, and the server refuses both.
  if (value.includes('?') || value.includes('#')) {
    return {
      canonicalUrl: null,
      error: 'Remove the query (?…) and fragment (#…) from the address.',
    }
  }
  const host = url.port === '' ? hostname : `${hostname}:${url.port}`
  const path = `${url.pathname.replace(/\/+$/, '')}/`
  return { canonicalUrl: `${url.protocol}//${host}${path}`, error: null }
}

/**
 * Checks a provider base URL the way the server does: an absolute `http` or `https` URL of at
 * most 2,048 characters, without a user name or password, query, fragment, whitespace, control
 * characters or backslashes. Returns a message, or `null` when the URL can be sent.
 */
export function checkProviderBaseUrl(value: string): string | null {
  return parseProviderBaseUrl(value).error
}

/**
 * Returns the form the server stores a provider base URL in, or `null` when the server would
 * refuse it. The scheme and host are lowercased, a default port and a trailing dot on the host are
 * dropped, and the path ends in exactly one slash, so `https://API.example.com:443/v1` and
 * `https://api.example.com/v1/` give the same result.
 */
export function canonicalProviderBaseUrl(value: string): string | null {
  return parseProviderBaseUrl(value).canonicalUrl
}

/** Reads the provider settings and whether they run. */
export function readProviderSettings(): Promise<OwnerApiResponse<ProviderSettingsView>> {
  return callAuthApi<ProviderSettingsView>('/api/auth/deep-enrichment/settings', { method: 'GET' })
}

/**
 * Replaces both provider choices; `null` turns one off. `200` returns the new settings. The
 * server refuses with `400` or `409` and a problem detail that never repeats the key.
 */
export function saveProviderSettings(
  input: ProviderSettingsInput,
): Promise<OwnerApiResponse<ProviderSettingsView>> {
  return callAuthApi<ProviderSettingsView>('/api/auth/deep-enrichment/settings', {
    method: 'PUT',
    json: input,
  })
}

/**
 * Schedules background re-embedding of stored text for the active embedding model. `202` means
 * scheduled (or already scheduled within the last minute); `503` means no embedding provider is
 * active.
 */
export function requestEmbeddingRebuild(): Promise<OwnerApiResponse> {
  return callAuthApi('/api/auth/deep-enrichment/rebuild')
}

/** A paired browser extension from `GET /api/auth/devices`, without its token. */
export interface PairedDevice {
  id: string
  name: string
  scopes: string[]
  createdAt: string
  /** When the owner revoked it, or `null` while it can still save captures. */
  revokedAt: string | null
}

/** Lists paired devices, newest first, including revoked ones. */
export function listPairedDevices(): Promise<OwnerApiResponse<PairedDevice[]>> {
  return callAuthApi<PairedDevice[]>('/api/auth/devices', { method: 'GET' })
}

/**
 * Revokes one device token. `204` means its next request is refused; other devices and the
 * browser session are untouched. `404` means it was already revoked or does not exist.
 */
export function revokePairedDevice(deviceId: string): Promise<OwnerApiResponse> {
  return callAuthApi(`/api/auth/devices/${encodeURIComponent(deviceId)}/revoke`)
}

/** Where the server takes Telegram bot settings from. */
export type TelegramBotManagement = 'Deployment' | 'Owner' | 'Unavailable'

/** Live state of the Telegram bot on the server. */
export type TelegramBotStatus = 'Off' | 'AwaitingPairing' | 'Running' | 'AuthError' | 'Blocked'

/**
 * `GET /api/auth/telegram/settings`. The server reports only whether it holds a bot token and
 * when a pairing code expires, never the token or the code.
 */
export interface TelegramBotSettingsView {
  management: TelegramBotManagement
  status: TelegramBotStatus
  /** Whether the owner can save a bot token; requires owner mode, key storage and a valid Bot API origin. */
  canStoreBotToken: boolean
  hasBotToken: boolean
  /** Bot username without `@`, or `null` when no bot is configured or its username is unavailable. */
  botUsername: string | null
  isPaired: boolean
  /** Paired Telegram account label in owner mode, or `null` when unpaired or set by deployment. */
  ownerDisplayName: string | null
  /** When the Telegram account was paired in owner mode, or `null`. */
  ownerPairedAt: string | null
  /** When the pending pairing code expires, or `null` when no unexpired code exists. */
  pairingExpiresAt: string | null
  /** Whether signed snapshot and image links are configured, so the bot can offer those buttons. */
  signedLinksEnabled: boolean
}

/** One-time challenge from `POST /api/auth/telegram/pairing`; the server never returns `code` again. */
export interface TelegramPairingChallenge {
  /** Code the owner sends to the bot in a private chat as `/start <code>`. */
  code: string
  /** `t.me` link that opens the bot with the code filled in. */
  deepLink: string
  expiresAt: string
  /** Updated settings view after starting the challenge. */
  settings: TelegramBotSettingsView
}

/** Reads the Telegram bot settings and live polling status. */
export function readTelegramSettings(): Promise<OwnerApiResponse<TelegramBotSettingsView>> {
  return callAuthApi<TelegramBotSettingsView>('/api/auth/telegram/settings', { method: 'GET' })
}

/**
 * Verifies a bot token with Telegram and saves it. `200` returns the updated settings; rotating
 * the token for the same bot keeps the paired account, while switching bots clears it. The server
 * refuses with `400`, `409` or `503` and a problem detail that never repeats the token.
 */
export function saveTelegramBotToken(
  token: string,
): Promise<OwnerApiResponse<TelegramBotSettingsView>> {
  return callAuthApi<TelegramBotSettingsView>('/api/auth/telegram/token', {
    method: 'PUT',
    json: { token },
  })
}

/** Removes the bot token, paired account and any pending pairing code. `200` returns the updated settings. */
export function removeTelegramBot(): Promise<OwnerApiResponse<TelegramBotSettingsView>> {
  return callAuthApi<TelegramBotSettingsView>('/api/auth/telegram/token', { method: 'DELETE' })
}

/**
 * Starts pairing with a new five-minute code, replacing any pending one. `409` means the bot is
 * outside owner mode, an account is already paired, or no usable bot token with a username is saved.
 */
export function startTelegramPairing(): Promise<OwnerApiResponse<TelegramPairingChallenge>> {
  return callAuthApi<TelegramPairingChallenge>('/api/auth/telegram/pairing')
}

/** Cancels any pending pairing code. `200` returns the updated settings. */
export function cancelTelegramPairing(): Promise<OwnerApiResponse<TelegramBotSettingsView>> {
  return callAuthApi<TelegramBotSettingsView>('/api/auth/telegram/pairing', { method: 'DELETE' })
}

/** Disconnects the paired Telegram account while keeping the bot token. `200` returns the updated settings. */
export function unpairTelegramOwner(): Promise<OwnerApiResponse<TelegramBotSettingsView>> {
  return callAuthApi<TelegramBotSettingsView>('/api/auth/telegram/owner', { method: 'DELETE' })
}
