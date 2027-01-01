<script setup lang="ts">
import { computed } from 'vue'
import { browser } from 'wxt/browser'
import ActionButton from '@/components/ActionButton.vue'
import ConfirmButton from '@/components/ConfirmButton.vue'
import type { BackgroundAction } from '@/composables/useExtensionStatus'
import { isOutboxFull } from '@/lib/extensionStatus'
import type { ExtensionStatus } from '@/lib/extensionStatus'
import { parseServerOrigin } from '@/lib/serverOrigin'
import {
  describeDelivery,
  describeQuarantine,
  formatCaptureCount,
  formatSize,
  formatTime,
} from '@/lib/statusText'

/**
 * Outbox counts and owner actions: retry, restore server access, and send or discard captures
 * the server refused or that were queued under an earlier pairing.
 */
const props = defineProps<{
  status: ExtensionStatus
  isBusy: boolean
  act: BackgroundAction
}>()

const outbox = computed(() => props.status.outbox)
const connection = computed(() => props.status.connection)
const isFull = computed(() => isOutboxFull(outbox.value))
const hasConflicts = computed(() =>
  outbox.value.quarantined.some((group) => group.reason === 'conflict' && group.count > 0),
)
const refusedCount = computed(() =>
  outbox.value.quarantined.reduce((total, group) => total + group.count, 0),
)

/** Requests permission for the paired server origin inside the click handler, then resumes delivery. */
async function allowAccess() {
  const parsed = connection.value ? parseServerOrigin(connection.value.serverOrigin) : null
  if (!parsed?.ok) {
    return
  }
  if (await browser.permissions.request({ origins: [parsed.server.permissionPattern] })) {
    await props.act({ type: 'outbox/deliver' })
  }
}
</script>

<template>
  <section aria-labelledby="outbox-heading" class="flex flex-col gap-4">
    <h2 id="outbox-heading" class="text-base font-semibold">Offline outbox</h2>
    <p class="text-sm text-pretty text-neutral-600 dark:text-neutral-400">
      Captures are saved in this browser first and sent, oldest first, once your server responds.
    </p>
    <dl class="grid grid-cols-[auto_1fr] gap-x-4 gap-y-2 text-sm">
      <dt class="text-neutral-600 dark:text-neutral-400">Waiting to send</dt>
      <dd class="tabular-nums">
        {{ formatCaptureCount(outbox.pending) }}
        <template v-if="outbox.pending > 0">
          ({{ outbox.pendingByTier.stream }} Stream, {{ outbox.pendingByTier.vault }} Vault)
        </template>
      </dd>
      <dt class="text-neutral-600 dark:text-neutral-400">Stored</dt>
      <dd class="tabular-nums">
        {{ formatSize(outbox.usedBytes) }} of {{ formatSize(outbox.limits.maxTotalBytes) }},
        {{ outbox.entryCount }} of {{ outbox.limits.maxEntries }} captures
      </dd>
    </dl>
    <p
      v-if="isFull"
      class="rounded-lg border border-amber-300 bg-amber-50 px-3 py-2 text-sm text-pretty text-amber-900 dark:border-amber-800 dark:bg-amber-950 dark:text-amber-200"
    >
      The outbox is full. New captures are refused until queued ones are sent or discarded.
    </p>
    <p v-if="status.delivery" class="text-sm text-pretty">
      {{ describeDelivery(status.delivery) }}
      <template v-if="status.delivery.nextAttemptAt !== null">
        Next try at {{ formatTime(status.delivery.nextAttemptAt) }}.
      </template>
    </p>
    <div v-if="connection" class="flex flex-wrap gap-2">
      <ActionButton
        v-if="status.delivery?.problem === 'permission-missing'"
        variant="primary"
        :disabled="isBusy"
        @click="allowAccess"
      >
        Allow access to server
      </ActionButton>
      <ActionButton
        v-else-if="outbox.pending > 0"
        :disabled="isBusy"
        @click="act({ type: 'outbox/deliver' })"
      >
        Send now
      </ActionButton>
    </div>

    <div v-if="refusedCount > 0" class="flex flex-col gap-2">
      <h3 class="text-sm font-semibold">Refused by the server</h3>
      <ul class="flex list-disc flex-col gap-1 ps-5 text-sm">
        <li v-for="group in outbox.quarantined" :key="group.reason">
          {{ describeQuarantine(group.reason) }}: {{ formatCaptureCount(group.count) }}
        </li>
      </ul>
      <p class="text-sm text-pretty text-neutral-600 dark:text-neutral-400">
        These captures won’t retry automatically. Discard them to free space.
      </p>
      <p v-if="hasConflicts" class="text-sm text-pretty">
        In Violet’s capture settings, turn on “Save a full-page screenshot with Vault pages” if you
        saved a screenshot, or turn it off if you didn’t. Then retry. The extension keeps the
        original captures unchanged.
      </p>
      <div class="flex flex-wrap gap-2">
        <ActionButton
          v-if="connection && hasConflicts"
          :disabled="isBusy"
          @click="act({ type: 'outbox/retry-conflicts', serverOrigin: connection.serverOrigin })"
        >
          Retry conflicts
        </ActionButton>
        <ConfirmButton
          :title="`Discard ${formatCaptureCount(refusedCount)}?`"
          description="The server refused these captures. Discarding deletes them from this browser for good."
          confirm-label="Discard"
          :disabled="isBusy"
          @confirm="act({ type: 'outbox/discard-quarantined' })"
        >
          Discard {{ formatCaptureCount(refusedCount) }}
        </ConfirmButton>
      </div>
    </div>

    <div v-if="outbox.held.length > 0" class="flex flex-col gap-2">
      <h3 class="text-sm font-semibold">Queued under an earlier connection</h3>
      <p class="text-sm text-pretty text-neutral-600 dark:text-neutral-400">
        These captures are never sent automatically. You can send captures for the server you’re
        connected to now with this connection, or discard them.
      </p>
      <ul role="list" class="flex flex-col gap-3">
        <li
          v-for="group in outbox.held"
          :key="group.serverOrigin"
          class="flex flex-col gap-2 rounded-lg border border-neutral-200 px-3 py-2 dark:border-neutral-800"
        >
          <p class="text-sm">
            {{ formatCaptureCount(group.count) }} for
            <span class="break-all" translate="no">{{ group.serverOrigin }}</span>
          </p>
          <div class="flex flex-wrap gap-2">
            <ActionButton
              v-if="connection?.serverOrigin === group.serverOrigin"
              :disabled="isBusy"
              @click="act({ type: 'outbox/adopt-held', serverOrigin: group.serverOrigin })"
            >
              Send with this connection
              <span class="sr-only"
                >: {{ formatCaptureCount(group.count) }} for {{ group.serverOrigin }}</span
              >
            </ActionButton>
            <ConfirmButton
              :title="`Discard ${formatCaptureCount(group.count)}?`"
              :description="`These captures for ${group.serverOrigin} were never sent. Discarding deletes them from this browser for good.`"
              confirm-label="Discard"
              :disabled="isBusy"
              @confirm="act({ type: 'outbox/discard-held', serverOrigin: group.serverOrigin })"
            >
              Discard
              <span class="sr-only"
                >{{ formatCaptureCount(group.count) }} for {{ group.serverOrigin }}</span
              >
            </ConfirmButton>
          </div>
        </li>
      </ul>
    </div>
  </section>
</template>
