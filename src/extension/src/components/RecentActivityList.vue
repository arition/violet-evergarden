<script setup lang="ts">
import { computed } from 'vue'
import { maxRecentActivity } from '@/lib/extensionStatus'
import type { RecentActivityItem, RecentActivityOutcome } from '@/lib/extensionStatus'
import { describeActivityOutcome, formatBytes, formatRelativeTime } from '@/lib/statusText'

/**
 * Newest-first list of recent captures from the local activity log. The popup shows a few in
 * compact rows; settings shows the whole log with titles and sizes. Entries only ever hold a
 * host name and a short title, so nothing here reveals a full address.
 */
const props = withDefaults(
  defineProps<{
    items: readonly RecentActivityItem[]
    /** Most entries to show. Defaults to the whole log. */
    maxItems?: number
    emptyMessage?: string
    /** Shorter rows for the popup: one name per entry and no capture size. */
    compact?: boolean
    /** Time the relative timestamps count from. Defaults to when the list renders. */
    now?: number
  }>(),
  {
    maxItems: maxRecentActivity,
    emptyMessage: 'Nothing captured yet.',
    compact: false,
    now: undefined,
  },
)

/** Display label for each capture kind. */
const kindLabels: Record<RecentActivityItem['kind'], string> = {
  webpage: 'Webpage',
  image: 'Image',
}

/** Status dot color for each outcome, paired with visible text so color is never the sole cue. */
const outcomeDotClasses: Record<RecentActivityOutcome, string> = {
  queued: 'bg-violet-500',
  delivered: 'bg-green-600',
  deduped: 'bg-green-600',
  quarantined: 'bg-red-600',
  dropped: 'bg-amber-500',
}

const visibleItems = computed(() => props.items.slice(0, Math.max(0, props.maxItems)))
const referenceTime = computed(() => props.now ?? Date.now())

/**
 * Whether an entry uses its host name as the primary label. Compact rows prefer the host; full
 * rows prefer the title and show the host beneath it.
 */
function isHostPrimary(item: RecentActivityItem): boolean {
  return item.host !== null && (props.compact || item.title === null)
}
</script>

<template>
  <p v-if="visibleItems.length === 0" class="text-sm text-neutral-600 dark:text-neutral-400">
    {{ emptyMessage }}
  </p>
  <ol v-else role="list" class="flex flex-col" :class="compact ? 'gap-1.5' : 'gap-2'">
    <li
      v-for="item in visibleItems"
      :key="item.id"
      class="flex min-w-0 flex-col rounded-lg border border-neutral-200 dark:border-neutral-800"
      :class="compact ? 'gap-0.5 px-2.5 py-1.5' : 'gap-1 px-3 py-2'"
    >
      <div class="flex min-w-0 items-baseline justify-between gap-2">
        <span
          v-if="isHostPrimary(item)"
          class="min-w-0 truncate text-sm font-medium"
          translate="no"
        >
          {{ item.host }}
        </span>
        <span v-else class="min-w-0 truncate text-sm font-medium">
          {{ item.title ?? 'Unnamed page' }}
        </span>
        <time
          :datetime="new Date(item.updatedAt).toISOString()"
          class="shrink-0 text-xs text-neutral-600 tabular-nums dark:text-neutral-400"
        >
          {{ formatRelativeTime(item.updatedAt, referenceTime) }}
        </time>
      </div>
      <p
        v-if="!compact && item.title !== null && item.host !== null"
        class="truncate text-xs text-neutral-600 dark:text-neutral-400"
        translate="no"
      >
        {{ item.host }}
      </p>
      <div
        class="flex flex-wrap items-center gap-x-2 gap-y-0.5 text-xs text-neutral-600 dark:text-neutral-400"
      >
        <span>{{ item.tier }} · {{ kindLabels[item.kind] }}</span>
        <span class="flex min-w-0 items-center gap-1.5 text-neutral-800 dark:text-neutral-200">
          <span
            aria-hidden="true"
            class="size-1.5 shrink-0 rounded-full"
            :class="outcomeDotClasses[item.outcome]"
          />
          {{ describeActivityOutcome(item) }}
        </span>
        <span v-if="item.savedBytes > 0" class="tabular-nums">
          saved {{ formatBytes(item.savedBytes) }}
        </span>
        <span v-if="!compact" class="tabular-nums">{{ formatBytes(item.byteSize) }}</span>
      </div>
    </li>
  </ol>
</template>
