import tailwindcss from '@tailwindcss/vite'
import { defineConfig } from 'wxt'

// Targets: `wxt build` outputs Chrome MV3, `-b edge` outputs Edge MV3, and `-b firefox`
// outputs WXT's Firefox default (MV2).
//
// Permissions: `storage` keeps the Device Token, `alarms` wakes the background to retry the
// outbox and poll a pending pairing. No host is granted at install. Settings asks for the one
// HTTPS server origin the owner enters, from a click, through the optional `https://*/*` grant.
// MV3 lists it under `optional_host_permissions`; MV2 has only `optional_permissions`. Capture
// permissions and content scripts stay omitted until the capture tasks need them.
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
    permissions: ['storage', 'alarms'],
    ...(manifestVersion === 3
      ? { optional_host_permissions: ['https://*/*'] }
      : { optional_permissions: ['https://*/*'] }),
  }),
  vite: () => ({
    plugins: [tailwindcss()],
  }),
})
