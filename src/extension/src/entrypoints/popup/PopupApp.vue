<script setup lang="ts">
import { browser } from 'wxt/browser'
import ActionButton from '@/components/ActionButton.vue'
import PopupStatusPanel from '@/components/PopupStatusPanel.vue'
import VaultSavePanel from '@/components/VaultSavePanel.vue'
import { useExtensionStatus } from '@/composables/useExtensionStatus'

// Toolbar popup: sync and current-page status with quick controls, Save to Vault for the active
// tab once paired, and a link to settings.
const { status, tabStatus, message, isBusy, act, refresh } = useExtensionStatus({
  trackActiveTab: true,
})

/** Opens the extension settings page and closes the popup. */
function openSettings() {
  void browser.runtime.openOptionsPage()
  window.close()
}
</script>

<template>
  <main
    class="flex w-96 flex-col gap-3 bg-white p-4 text-neutral-900 dark:bg-neutral-900 dark:text-neutral-100"
  >
    <h1 class="text-lg font-semibold tracking-tight text-balance" translate="no">
      Violet Evergarden
    </h1>
    <p class="text-sm text-pretty text-neutral-600 dark:text-neutral-400">
      Save the webpages and images you browse to your self-hosted memory.
    </p>
    <PopupStatusPanel
      v-if="status"
      :status="status"
      :tab-status="tabStatus"
      :is-busy="isBusy"
      :act="act"
      @open-settings="openSettings"
    />
    <!-- Present from the first render so screen readers announce later changes. -->
    <div role="status" aria-live="polite" class="text-sm text-pretty empty:hidden">
      <p v-if="message">{{ message }}</p>
    </div>
    <VaultSavePanel
      v-if="status?.connection"
      :server-origin="status.connection.serverOrigin"
      @saved="refresh"
    />
    <div class="flex flex-wrap gap-2">
      <ActionButton :variant="status?.connection ? 'secondary' : 'primary'" @click="openSettings">
        Open settings
      </ActionButton>
    </div>
  </main>
</template>
