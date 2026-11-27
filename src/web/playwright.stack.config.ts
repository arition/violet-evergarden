import { defineConfig, devices } from '@playwright/test'
import { readStackState } from './e2e-stack/stackState.ts'

const stack = readStackState()

// Node-side API clients in the test workers trust the stack's self-signed certificate. Workers
// read this variable when they start, so it must be set before Playwright spawns them.
process.env.NODE_EXTRA_CA_CERTS = stack.tlsCertificatePath

/**
 * Full-stack Playwright suite against the composed services started by `e2e-stack/stack/run.ts up`:
 * the API, PostgreSQL, renderer, local models, and built browser extension, with stand-ins for the
 * Telegram Bot API and AI providers. Browser API routes are unmocked.
 *
 * The tests share one owner account and library, so they run sequentially. `setup` creates the
 * owner; `final` modifies sign-in (logout, TOTP, passkeys, throttling) and embedding settings last.
 */
export default defineConfig({
  testDir: './e2e-stack',
  fullyParallel: false,
  workers: 1,
  forbidOnly: !!process.env.CI,
  retries: 0,
  timeout: 180_000,
  expect: { timeout: 15_000 },
  reporter: 'list',
  use: {
    baseURL: stack.origin,
    trace: 'retain-on-failure',
    launchOptions: {
      // Trusts exactly the stack's generated key, so pages load as a valid secure origin.
      args: [`--ignore-certificate-errors-spki-list=${stack.tlsSpkiHash}`],
    },
  },
  projects: [
    {
      name: 'setup',
      testMatch: /owner-bootstrap\.setup\.ts/,
      use: { ...devices['Desktop Chrome'] },
    },
    {
      name: 'stack',
      testMatch: /\.stack\.ts/,
      dependencies: ['setup'],
      use: { ...devices['Desktop Chrome'], storageState: stack.ownerStorageStatePath },
    },
    {
      name: 'final',
      testMatch: /\.final\.ts/,
      dependencies: ['stack'],
      use: { ...devices['Desktop Chrome'], storageState: stack.ownerStorageStatePath },
    },
  ],
})
