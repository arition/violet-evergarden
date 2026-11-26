<script setup lang="ts">
import { browser } from 'wxt/browser'
import ActionButton from '@/components/ActionButton.vue'
import VaultSavePanel from '@/components/VaultSavePanel.vue'
import { useExtensionStatus } from '@/composables/useExtensionStatus'
import { formatCaptureCount } from '@/lib/statusText'

// Popup for the extension's toolbar button: connection state, queue size, Save to Vault for the
// current tab once paired, and a way to settings.
const { status, message, refresh } = useExtensionStatus()

function openSettings() {
  void browser.runtime.openOptionsPage()
  window.close()
}
</script>

<template>
  <main
    class="flex w-80 flex-col gap-3 bg-white p-4 text-neutral-900 dark:bg-neutral-900 dark:text-neutral-100"
  >
    <h1 class="text-lg font-semibold tracking-tight text-balance" translate="no">
      Violet Evergarden
    </h1>
    <p class="text-sm text-pretty text-neutral-600 dark:text-neutral-400">
      Save the webpages and images you browse to your self-hosted memory.
    </p>
    <div role="status" aria-live="polite" class="flex flex-col gap-1 text-sm">
      <template v-if="status">
        <p v-if="status.connection">
          Connected to
          <span class="break-all" translate="no">{{ status.connection.serverOrigin }}</span>
        </p>
        <p v-else-if="status.pairing">Waiting for approval in Violet</p>
        <p v-else-if="status.issue">
          The server no longer accepts this browser. Pair again in settings.
        </p>
        <p v-else>Not connected to a server</p>
        <p v-if="status.connection">
          {{
            status.passiveCapture.paused
              ? 'Passive capture paused'
              : status.websiteAccess
                ? 'Passive capture on'
                : 'Passive capture needs website access in settings'
          }}
        </p>
        <p v-if="status.outbox.pending > 0" class="tabular-nums">
          {{ formatCaptureCount(status.outbox.pending) }} waiting to send
        </p>
      </template>
      <p v-else-if="message">{{ message }}</p>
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
