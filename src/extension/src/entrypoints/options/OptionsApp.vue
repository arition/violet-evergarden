<script setup lang="ts">
import MetricsPanel from '@/components/MetricsPanel.vue'
import OutboxPanel from '@/components/OutboxPanel.vue'
import PassiveCapturePanel from '@/components/PassiveCapturePanel.vue'
import ServerConnectionPanel from '@/components/ServerConnectionPanel.vue'
import { useExtensionStatus } from '@/composables/useExtensionStatus'

// Settings page: server pairing, passive capture rules, the offline outbox and local metrics.
// It never sees the stored token.
const { status, message, isBusy, act } = useExtensionStatus()
</script>

<template>
  <main
    class="mx-auto flex min-h-dvh w-full max-w-xl flex-col gap-8 bg-white px-6 py-10 text-neutral-900 dark:bg-neutral-900 dark:text-neutral-100"
  >
    <header class="flex flex-col gap-2">
      <h1 class="text-xl font-semibold tracking-tight text-balance">
        <span translate="no">Violet Evergarden</span> settings
      </h1>
      <p class="text-sm text-pretty text-neutral-600 dark:text-neutral-400">
        Pair this browser with your Violet server. The extension sends nothing until it is paired.
      </p>
    </header>

    <!-- Present from the first render so screen readers announce later changes. -->
    <div role="status" aria-live="polite" class="empty:hidden">
      <p
        v-if="message"
        class="rounded-lg border border-red-300 bg-red-50 px-3 py-2 text-sm text-pretty text-red-800 dark:border-red-900 dark:bg-red-950 dark:text-red-200"
      >
        {{ message }}
      </p>
    </div>

    <p v-if="status === null && !message" class="text-sm text-neutral-600 dark:text-neutral-400">
      Loading settings…
    </p>
    <template v-else-if="status">
      <ServerConnectionPanel :status="status" :is-busy="isBusy" :act="act" />
      <hr class="border-neutral-200 dark:border-neutral-800" />
      <PassiveCapturePanel :status="status" :is-busy="isBusy" :act="act" />
      <hr class="border-neutral-200 dark:border-neutral-800" />
      <OutboxPanel :status="status" :is-busy="isBusy" :act="act" />
      <hr class="border-neutral-200 dark:border-neutral-800" />
      <MetricsPanel :status="status" :is-busy="isBusy" :act="act" />
    </template>
  </main>
</template>
