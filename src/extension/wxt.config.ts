import tailwindcss from '@tailwindcss/vite'
import { defineConfig } from 'wxt'

// Targets: `wxt build` outputs Chrome MV3, `-b edge` outputs Edge MV3, and `-b firefox`
// outputs WXT's Firefox default (MV2).
//
// Permissions: `storage` keeps the Device Token, `alarms` wakes the background to retry the
// outbox and poll a pending pairing, and `scripting` injects the passive observer into a tab
// after the privacy policy allowed it. `activeTab` gives the background temporary access to
// the one tab where the owner opened the popup or used the context menu, which explicit Vault
// saves need to read the page and take a screenshot, and `contextMenus` adds **Save Image to
// Vault** (Firefox accepts it as an alias of `menus`). Neither shows an install warning in
// Chromium. No host is granted at install, and the manifest lists no content scripts (the
// observer and the Vault script use WXT's `registration: 'runtime'`). Settings asks, from a
// click, for the one HTTPS server origin the owner enters, and separately for passive capture's
// access to websites, both through the optional `http://*/*` and `https://*/*` patterns.
// MV3 lists them under `optional_host_permissions`; MV2 has only `optional_permissions`.
//
// `wxt build -b firefox` prints two warnings when `browser_specific_settings.gecko` omits `id`
// and `data_collection_permissions`:
// - `gecko.id`: required for Firefox MV3 and AMO signing, and recommended for MV2; temporary
//   local MV2 installs load without it, while AMO locks the ID permanently once published.
// - `gecko.data_collection_permissions`: required by Mozilla for new AMO extensions since
//   November 3, 2025 to declare built-in data-consent categories before publication.
export default defineConfig({
  srcDir: 'src',
  modules: ['@wxt-dev/module-vue'],
  manifest: ({ manifestVersion }) => ({
    name: 'Violet Evergarden',
    description: 'Save the webpages and images you browse to your self-hosted memory.',
    permissions: ['storage', 'alarms', 'scripting', 'activeTab', 'contextMenus'],
    ...(manifestVersion === 3
      ? { optional_host_permissions: ['http://*/*', 'https://*/*'] }
      : { optional_permissions: ['http://*/*', 'https://*/*'] }),
  }),
  vite: () => ({
    plugins: [tailwindcss()],
  }),
})
