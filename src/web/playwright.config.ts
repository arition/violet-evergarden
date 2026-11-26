import { defineConfig, devices } from '@playwright/test'

/** Port for the production preview build the browser tests run against. */
const previewPort = 4173

/**
 * Real-browser tests for the owner sign-in, pairing and library workspace screens. Each test
 * answers `/api/*` requests with synthetic fixtures inside the browser, so no backend, database
 * or real credential is involved. Full-stack checks against a running server belong to task 8.2.
 */
export default defineConfig({
  testDir: './e2e',
  fullyParallel: true,
  forbidOnly: !!process.env.CI,
  retries: process.env.CI ? 1 : 0,
  reporter: 'list',
  use: {
    // localhost is a secure context, which WebAuthn and the auth screens require.
    baseURL: `http://localhost:${previewPort}`,
    trace: 'retain-on-failure',
  },
  projects: [{ name: 'chromium', use: { ...devices['Desktop Chrome'] } }],
  webServer: {
    command: `pnpm exec vite build && pnpm exec vite preview --host localhost --port ${previewPort} --strictPort`,
    url: `http://localhost:${previewPort}`,
    reuseExistingServer: !process.env.CI,
    timeout: 120_000,
  },
})
