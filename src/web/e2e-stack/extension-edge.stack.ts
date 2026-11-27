import { launchExtension, pairExtension, storedDeviceToken } from './extensionHarness.ts'
import { bearerApi, expect, test, uniqueSuffix } from './stackTest.ts'

/**
 * Pairs the Edge build of the extension. Playwright's Chromium stands in for Microsoft Edge,
 * which shares its engine and extension APIs; branded Edge no longer loads unpacked extensions
 * from the command line. The Chrome build runs the full capture suite in extension-capture.
 */
test('the Edge build pairs and authenticates preflight and capture with its stored token', async ({
  playwright,
  stack,
}) => {
  const browser = await launchExtension(stack, { build: 'edge-mv3' })
  try {
    const deviceName = `Edge e2e ${uniqueSuffix()}`
    const settings = await pairExtension(browser, stack, deviceName)
    await settings.close()
    const token = await storedDeviceToken(browser)
    expect(token).toMatch(/^ve_pat_/)

    const device = await bearerApi(playwright, stack, token!)
    const preflight = await device.post('/api/ingest/preflight', {
      data: { sha256Hashes: [], canonicalUrls: ['https://edge.example.net/'] },
    })
    expect(preflight.status()).toBe(200)
    const capture = await device.post('/api/ingest/webpage', {
      data: {
        tier: 'Stream',
        url: `https://edge.example.net/${uniqueSuffix()}`,
        title: 'Captured with the Edge build token',
        readableMarkdown: 'Sent with the token the Edge build stored.',
      },
    })
    expect(capture.status()).toBe(200)
    await device.dispose()
  } finally {
    await browser.close()
  }
})
