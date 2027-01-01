<script setup lang="ts">
import { computed, shallowRef, watch } from 'vue'
import ConfirmButton from '@/components/ConfirmButton.vue'
import RecentActivityList from '@/components/RecentActivityList.vue'
import type { BackgroundAction } from '@/composables/useExtensionStatus'
import type { CaptureCounters, ExtensionStatus } from '@/lib/extensionStatus'
import { formatBytes, formatDateTime } from '@/lib/statusText'

/**
 * Settings section for local capture and delivery metrics, timestamps, the full recent activity
 * log, and metric reset. Shown even while disconnected because local history persists until the
 * owner resets it.
 */
const props = defineProps<{
  status: ExtensionStatus
  isBusy: boolean
  act: BackgroundAction
}>()

/** One row in the metrics table, reading either a capture count or a byte total. */
interface MetricRow {
  id: string
  label: string
  read: (counters: CaptureCounters) => number
  isBytes?: boolean
}

/** Labeled section of rows in the metrics table. */
interface MetricGroup {
  id: string
  heading: string
  rows: readonly MetricRow[]
}

/** Timestamp entry in the summary list beneath the counters table. */
interface TimestampRow {
  id: string
  label: string
  timestamp: number | null
  emptyText?: string
}

/** Builds the Stream and Vault webpage and image rows for a counter stage. */
function buildTierRows(stage: 'queued' | 'delivered'): MetricRow[] {
  return [
    {
      id: 'stream-webpage',
      label: 'Stream pages',
      read: (counters) => counters[stage].stream.webpage,
    },
    {
      id: 'stream-image',
      label: 'Stream images',
      read: (counters) => counters[stage].stream.image,
    },
    {
      id: 'vault-webpage',
      label: 'Vault pages',
      read: (counters) => counters[stage].vault.webpage,
    },
    {
      id: 'vault-image',
      label: 'Vault images',
      read: (counters) => counters[stage].vault.image,
    },
  ]
}

/** Sections and rows of the metrics table, in display order. */
const metricGroups: readonly MetricGroup[] = [
  { id: 'queued', heading: 'Captured', rows: buildTierRows('queued') },
  { id: 'delivered', heading: 'Sent to the server', rows: buildTierRows('delivered') },
  {
    id: 'delivery',
    heading: 'Delivery',
    rows: [
      {
        id: 'dedup-hits',
        label: 'Images already on the server',
        read: (counters) => counters.dedupHits,
      },
      {
        id: 'bytes-uploaded',
        label: 'Uploaded',
        read: (counters) => counters.bytesUploaded,
        isBytes: true,
      },
      {
        id: 'bytes-saved',
        label: 'Saved by deduplication',
        read: (counters) => counters.bytesSaved,
        isBytes: true,
      },
      { id: 'retries', label: 'Temporary retries', read: (counters) => counters.retries },
      // Distinct from OutboxPanel's "Refused by the server" heading, which appears only while items are quarantined.
      {
        id: 'quarantined',
        label: 'Refused by server',
        read: (counters) => counters.quarantined,
      },
      {
        id: 'dropped',
        label: 'Not saved: outbox full or too large',
        read: (counters) => counters.dropped,
      },
    ],
  },
]

const metrics = computed(() => props.status.metrics)

const timestampRows = computed<TimestampRow[]>(() => [
  { id: 'started', label: 'Counting since', timestamp: metrics.value.startedAt },
  {
    id: 'last-captured',
    label: 'Last captured',
    timestamp: metrics.value.lastCapturedAt,
    emptyText: 'Never',
  },
  {
    id: 'last-delivered',
    label: 'Last sent',
    timestamp: metrics.value.lastDeliveredAt,
    emptyText: 'Not yet',
  },
])

/** Anchors relative activity timestamps to the latest status snapshot. */
const referenceTime = shallowRef(Date.now())
watch(
  () => props.status,
  () => {
    referenceTime.value = Date.now()
  },
)

/** Formats one metric row's value from a counters window as bytes or a plain count. */
function formatMetricValue(row: MetricRow, counters: CaptureCounters): string {
  const value = row.read(counters)
  return row.isBytes ? formatBytes(value) : String(value)
}
</script>

<template>
  <section aria-labelledby="metrics-heading" class="flex flex-col gap-4">
    <h2 id="metrics-heading" class="text-base font-semibold">Activity and metrics</h2>
    <p class="text-sm text-pretty text-neutral-600 dark:text-neutral-400">
      Counted in this browser only. None of this is sent to your server.
    </p>

    <table class="w-full border-collapse text-sm">
      <caption class="sr-only">
        Capture and delivery counts for today and all time
      </caption>
      <thead>
        <tr class="border-b border-neutral-200 dark:border-neutral-800">
          <td />
          <th scope="col" class="py-1.5 ps-4 text-end font-medium">Today</th>
          <th scope="col" class="py-1.5 ps-4 text-end font-medium">All time</th>
        </tr>
      </thead>
      <tbody v-for="group in metricGroups" :key="group.id">
        <tr>
          <th
            scope="rowgroup"
            colspan="3"
            class="pt-3 pb-1 text-start text-xs font-semibold text-neutral-600 dark:text-neutral-400"
          >
            {{ group.heading }}
          </th>
        </tr>
        <tr
          v-for="row in group.rows"
          :key="row.id"
          class="border-b border-neutral-100 last:border-b-0 dark:border-neutral-800/60"
        >
          <th scope="row" class="py-1.5 text-start font-normal">{{ row.label }}</th>
          <td class="py-1.5 ps-4 text-end tabular-nums">
            {{ formatMetricValue(row, metrics.today) }}
          </td>
          <td class="py-1.5 ps-4 text-end tabular-nums">
            {{ formatMetricValue(row, metrics.allTime) }}
          </td>
        </tr>
      </tbody>
    </table>

    <dl class="grid grid-cols-[auto_1fr] gap-x-4 gap-y-2 text-sm">
      <template v-for="row in timestampRows" :key="row.id">
        <dt class="text-neutral-600 dark:text-neutral-400">{{ row.label }}</dt>
        <dd class="tabular-nums">
          <time v-if="row.timestamp !== null" :datetime="new Date(row.timestamp).toISOString()">
            {{ formatDateTime(row.timestamp) }}
          </time>
          <template v-else>{{ row.emptyText }}</template>
        </dd>
      </template>
    </dl>

    <div class="flex flex-col gap-2">
      <h3 class="text-sm font-semibold">Recent activity</h3>
      <RecentActivityList :items="metrics.recent" :now="referenceTime" />
    </div>

    <div class="flex flex-wrap gap-2">
      <ConfirmButton
        title="Reset metrics?"
        description="Every count goes back to zero and recent activity is cleared. Captures waiting in the outbox stay and still send."
        confirm-label="Reset"
        :disabled="isBusy"
        @confirm="act({ type: 'metrics/reset' })"
      >
        Reset metrics
      </ConfirmButton>
    </div>
  </section>
</template>
