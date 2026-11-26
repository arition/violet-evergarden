import { browser } from 'wxt/browser'
import type { Browser } from 'wxt/browser'
import { readPassiveCaptureSettings } from '@/lib/passiveCapturePolicy'
import type { PassiveCaptureSettings, PassiveTabContext } from '@/lib/passiveCapturePolicy'

/**
 * Passive capture settings in `browser.storage.local`. Only the background reads and writes
 * them; extension pages change them through runtime messages, as with the Device Token. They
 * hold the owner's pause switch and domain rules, with no record of visited pages.
 */
const settingsKey = 'violet:passiveCapture'

/** Reads the stored settings. A malformed record comes back paused (see `readPassiveCaptureSettings`). */
export async function loadPassiveCaptureSettings(): Promise<PassiveCaptureSettings> {
  return readPassiveCaptureSettings((await browser.storage.local.get(settingsKey))[settingsKey])
}

/** Replaces the stored settings. */
export async function savePassiveCaptureSettings(settings: PassiveCaptureSettings) {
  await browser.storage.local.set({ [settingsKey]: settings })
}

/**
 * Builds the policy's view of a tab from the browser's own tab record. Only `url` and
 * `incognito` are read, and any value other than `incognito: false` counts as private.
 */
export function buildPassiveTabContext(
  tab: Pick<Browser.tabs.Tab, 'url' | 'incognito'>,
): PassiveTabContext {
  return { url: tab.url, isIncognito: tab.incognito !== false }
}
