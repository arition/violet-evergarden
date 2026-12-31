import { browser } from 'wxt/browser'
import type { ConnectionIssueView, ConnectionView } from '@/lib/extensionStatus'
import { isDeviceToken } from '@/lib/pairingInput'
import type { OutboxBinding } from './captureOutbox'

/**
 * The paired server and the Device Token the background uses for capture requests.
 *
 * Stored in `browser.storage.local` so it survives browser restarts. Extension pages read
 * `ConnectionView` through runtime messages instead of reading `storage.local` directly.
 * Browsers expose `storage.local` to content scripts by default; `restrictLocalStorageToExtensionContexts`
 * narrows it to trusted extension pages/workers on Chromium 140+, while Firefox lacks
 * `storage.local.setAccessLevel` (Bugzilla 1724754).
 */
export interface DeviceConnection {
  serverOrigin: string
  /**
   * Random ID created locally for each pairing or manual token. Outbox entries carry it so
   * captures queued under one pairing are never sent with another without the owner's say.
   */
  pairingId: string
  deviceName: string
  /** Server device ID from a pairing exchange, or null for a manually entered token. */
  deviceId: string | null
  /** `ve_pat_...` bearer with the `capture` scope. */
  token: string
  connectedAt: number
}

const connectionKey = 'violet:deviceConnection'
const issueKey = 'violet:connectionIssue'
const visualSettingKey = 'violet:visualSnapshots'

/**
 * Restricts `browser.storage.local` to trusted extension contexts where supported (Chrome/Edge
 * 140+). Firefox does not implement `storage.local.setAccessLevel` (Bugzilla 1724754), and
 * browsers expose `storage.local` to content scripts by default, so future content scripts must
 * still treat `storage.local` as off-limits for credentials or untrusted page data.
 */
export async function restrictLocalStorageToExtensionContexts() {
  if (typeof browser.storage.local.setAccessLevel !== 'function') {
    return
  }
  try {
    await browser.storage.local.setAccessLevel({ accessLevel: 'TRUSTED_CONTEXTS' })
  } catch {
    // Older browsers may expose `setAccessLevel` on `StorageArea` only for `storage.session`.
  }
}

/** Reads the stored connection, ignoring a record that does not have the expected shape. */
export async function loadConnection(): Promise<DeviceConnection | null> {
  const stored: unknown = (await browser.storage.local.get(connectionKey))[connectionKey]
  return isDeviceConnection(stored) ? stored : null
}

/** Identifies a pairing without keeping its token in observer sessions or the outbox. */
export function bindingOf(connection: DeviceConnection): OutboxBinding {
  return { serverOrigin: connection.serverOrigin, pairingId: connection.pairingId }
}

/** Stores a new connection and any screenshot policy learned while verifying its token. */
export async function saveConnection(
  connection: DeviceConnection,
  visualSnapshotsEnabled?: boolean,
) {
  await browser.storage.local.set({
    [connectionKey]: connection,
    [visualSettingKey]:
      typeof visualSnapshotsEnabled === 'boolean'
        ? { pairingId: connection.pairingId, enabled: visualSnapshotsEnabled }
        : null,
  })
  await browser.storage.local.remove(issueKey)
}

/** Only use an offline screenshot policy reported for this pairing. */
export async function cachedVisualSnapshotSetting(
  connection: DeviceConnection,
): Promise<boolean | null> {
  const stored: unknown = (await browser.storage.local.get(visualSettingKey))[visualSettingKey]
  if (typeof stored === 'object' && stored !== null) {
    const record = stored as { pairingId?: unknown; enabled?: unknown }
    if (record.pairingId === connection.pairingId && typeof record.enabled === 'boolean') {
      return record.enabled
    }
  }
  return null
}

/** Cache policy changes from page and image preflights, ignoring replies from an old pairing. */
export async function rememberVisualSnapshotSetting(
  connection: DeviceConnection,
  enabled: boolean,
) {
  try {
    if (
      typeof enabled !== 'boolean' ||
      (await cachedVisualSnapshotSetting(connection)) === enabled
    ) {
      return
    }
    if ((await loadConnection())?.pairingId === connection.pairingId) {
      await browser.storage.local.set({
        [visualSettingKey]: { pairingId: connection.pairingId, enabled },
      })
    }
  } catch {
    // A full cache must not block an upload or change the policy for this online save.
  }
}

/** Forgets the token, for example when the owner disconnects. */
export async function clearConnection() {
  await browser.storage.local.remove([connectionKey, issueKey])
}

/**
 * Deletes a token the server refused and remembers why, so settings can ask the owner to pair
 * again. Queued captures stay in the outbox, bound to the old pairing.
 */
export async function rejectConnection(connection: DeviceConnection, now: number) {
  const issue: ConnectionIssueView = {
    kind: 'credentials-rejected',
    serverOrigin: connection.serverOrigin,
    at: now,
  }
  await browser.storage.local.remove(connectionKey)
  await browser.storage.local.set({ [issueKey]: issue })
}

/** Reads the last connection problem, if the token was refused. */
export async function loadConnectionIssue(): Promise<ConnectionIssueView | null> {
  const stored: unknown = (await browser.storage.local.get(issueKey))[issueKey]
  return isConnectionIssueView(stored) ? stored : null
}

/** Picks the details extension pages may show, leaving the token behind. */
export function viewConnection(connection: DeviceConnection): ConnectionView {
  return {
    serverOrigin: connection.serverOrigin,
    deviceName: connection.deviceName,
    connectedAt: connection.connectedAt,
  }
}

/** Checks a stored record field by field, including the token's exact shape. */
function isDeviceConnection(value: unknown): value is DeviceConnection {
  if (typeof value !== 'object' || value === null) {
    return false
  }
  const record = value as Record<string, unknown>
  return (
    typeof record.serverOrigin === 'string' &&
    typeof record.pairingId === 'string' &&
    typeof record.deviceName === 'string' &&
    (record.deviceId === null || typeof record.deviceId === 'string') &&
    typeof record.token === 'string' &&
    isDeviceToken(record.token) &&
    typeof record.connectedAt === 'number' &&
    Number.isFinite(record.connectedAt)
  )
}

/** Checks a stored connection issue record field by field. */
function isConnectionIssueView(value: unknown): value is ConnectionIssueView {
  if (typeof value !== 'object' || value === null) {
    return false
  }
  const record = value as Record<string, unknown>
  return (
    record.kind === 'credentials-rejected' &&
    typeof record.serverOrigin === 'string' &&
    typeof record.at === 'number' &&
    Number.isFinite(record.at)
  )
}
