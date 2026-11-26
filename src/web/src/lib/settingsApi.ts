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
  /** Allowed base URL in owner mode, or the provider origin without path segments in deployment mode. */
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
  /** Whether the owner can enter API keys; false without the operator's key storage. */
  canStoreApiKeys: boolean
  /** Endpoints the operator allows the owner to choose, in canonical form. */
  allowedBaseUrls: string[]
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

/** Largest embedding dimension the server accepts. */
export const maxEmbeddingDimensions = 4096

/** Reads the provider settings and whether they run. */
export function readProviderSettings(): Promise<OwnerApiResponse<ProviderSettingsView>> {
  return callAuthApi<ProviderSettingsView>('/api/auth/deep-enrichment/settings', { method: 'GET' })
}

/**
 * Replaces both provider choices; `null` turns one off. `200` returns the new settings. The
 * server refuses with `400` or `409` and a problem detail that never repeats the key.
 */
export function saveProviderSettings(input: {
  vision: ProviderInput | null
  embeddings: ProviderInput | null
}): Promise<OwnerApiResponse<ProviderSettingsView>> {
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
