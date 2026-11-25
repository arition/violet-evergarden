import vue from '@vitejs/plugin-vue'
import { defineConfig } from 'vitest/config'
import { WxtVitest } from 'wxt/testing/vitest-plugin'

// Vitest configuration for WXT extension unit and component tests.
export default defineConfig({
  // WxtVitest wires WXT's aliases, auto-imports, runtime env, and fake-browser polyfill,
  // without running `wxt.config.vite` (where `@wxt-dev/module-vue` registers `@vitejs/plugin-vue`).
  plugins: [vue(), WxtVitest()],
  test: {
    environment: 'jsdom',
  },
})
