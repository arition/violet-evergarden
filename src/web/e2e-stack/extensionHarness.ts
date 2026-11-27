import { cpSync, existsSync, mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs'
import { tmpdir } from 'node:os'
import { join } from 'node:path'
import { chromium, expect } from '@playwright/test'
import type { BrowserContext, Cookie, Page, Worker } from '@playwright/test'
import type { StackState } from './stackState.ts'

/**
 * Chromium-based builds that `pnpm --filter extension build` and `build:edge` write. Both load in
 * Playwright's Chromium; the Edge build differs only in its manifest and browser target.
 */
export type ExtensionBuild = 'chrome-mv3' | 'edge-mv3'

/** Chromium with the built extension installed, plus the paths to clean up afterwards. */
export interface ExtensionBrowser {
  context: BrowserContext
  extensionId: string
  /** The extension's background service worker, for reading its storage. */
  background: Worker
  close(): Promise<void>
}

/**
 * Installs a copy of the built Chrome extension in a fresh Chromium profile, seeded with the
 * owner's signed-in cookies.
 *
 * Playwright cannot click Chrome's permission prompt, so the copy's manifest also lists the
 * optional host patterns as granted at install. Settings then shows website access as allowed,
 * which is the state after the owner clicks Allow; the extension's own code and checks are
 * unchanged.
 */
export async function launchExtension(
  stack: StackState,
  options: { mappedHosts?: string[]; build?: ExtensionBuild } = {},
): Promise<ExtensionBrowser> {
  const build = options.build ?? 'chrome-mv3'
  const extensionBuild = join(import.meta.dirname, '../../extension/.output', build)
  if (!existsSync(join(extensionBuild, 'manifest.json'))) {
    throw new Error(`Build the extension first: pnpm --filter extension build (${build})`)
  }
  const extensionPath = mkdtempSync(join(tmpdir(), 'violet-e2e-extension-'))
  cpSync(extensionBuild, extensionPath, { recursive: true })
  const manifestPath = join(extensionPath, 'manifest.json')
  const manifest = JSON.parse(readFileSync(manifestPath, 'utf8')) as Record<string, string[]>
  manifest.host_permissions = [
    ...(manifest.host_permissions ?? []),
    ...(manifest.optional_host_permissions ?? []),
  ]
  writeFileSync(manifestPath, JSON.stringify(manifest))

  const mappedHosts = options.mappedHosts ?? []
  const args = [
    `--disable-extensions-except=${extensionPath}`,
    `--load-extension=${extensionPath}`,
    `--ignore-certificate-errors-spki-list=${stack.tlsSpkiHash}`,
  ]
  if (mappedHosts.length > 0) {
    // Public-looking names for the loopback fixture site; passive capture skips localhost.
    args.push(
      `--host-resolver-rules=${mappedHosts.map((host) => `MAP ${host} 127.0.0.1`).join(',')}`,
    )
  }

  const profile = mkdtempSync(join(tmpdir(), 'violet-e2e-profile-'))
  const context = await chromium.launchPersistentContext(profile, {
    // The full Chromium build runs extensions in headless mode; the headless shell does not.
    channel: 'chromium',
    headless: true,
    viewport: { width: 1280, height: 900 },
    args,
  })
  const { cookies } = JSON.parse(readFileSync(stack.ownerStorageStatePath, 'utf8')) as {
    cookies: Cookie[]
  }
  await context.addCookies(cookies)
  const background =
    context.serviceWorkers().find((worker) => worker.url().startsWith('chrome-extension://')) ??
    (await context.waitForEvent('serviceworker'))
  const extensionId = new URL(background.url()).host
  return {
    context,
    extensionId,
    background,
    async close() {
      await context.close()
      rmSync(profile, { recursive: true, force: true })
      rmSync(extensionPath, { recursive: true, force: true })
    },
  }
}

/** The device's bearer token, read from the extension's own storage. */
export async function storedDeviceToken(browser: ExtensionBrowser): Promise<string | undefined> {
  return browser.background.evaluate(async () => {
    // The callback runs in the extension's service worker, where `chrome` is a global.
    const { chrome } = globalThis as unknown as {
      chrome: { storage: { local: { get(key: string): Promise<Record<string, unknown>> } } }
    }
    const stored = await chrome.storage.local.get('violet:deviceConnection')
    return (stored['violet:deviceConnection'] as { token?: string } | undefined)?.token
  })
}

/** Opens extension settings in a new tab. */
export async function openExtensionSettings(browser: ExtensionBrowser): Promise<Page> {
  const settings = await browser.context.newPage()
  await settings.goto(`chrome-extension://${browser.extensionId}/options.html`)
  return settings
}

/**
 * Runs the pairing ceremony from extension settings: the extension asks the server for a code and
 * opens the approval page, where the signed-in owner approves it. Resolves with the open settings
 * page once it shows the connected server.
 */
export async function pairExtension(
  browser: ExtensionBrowser,
  stack: StackState,
  deviceName: string,
): Promise<Page> {
  const settings = await openExtensionSettings(browser)
  await settings.getByLabel('Server address').fill(stack.origin)
  await settings.getByLabel('Device name').fill(deviceName)
  const approvalTab = browser.context.waitForEvent('page', (page) =>
    page.url().startsWith(`${stack.origin}/pair`),
  )
  await settings.getByRole('button', { name: 'Pair with server' }).click()
  await expect(
    settings.getByRole('heading', { name: 'Approve this browser in Violet' }),
  ).toBeVisible()

  // The extension opened the approval page; the signed-in owner approves the shown code.
  const approval = await approvalTab
  await expect(approval).toHaveURL(`${stack.origin}/pair`)
  const code = await settings.locator('code').first().textContent()
  await expect(approval.getByLabel('Pairing code')).toHaveValue(code!.trim())
  await approval.getByRole('button', { name: 'Approve extension' }).click()
  await expect(approval.getByRole('status')).toContainText('Extension approved')
  await approval.close()

  // The open settings page polls the exchange every five seconds.
  await expect(settings.getByRole('heading', { name: 'Connected server' })).toBeVisible({
    timeout: 30_000,
  })
  await expect(settings.getByText(deviceName)).toBeVisible()
  return settings
}
