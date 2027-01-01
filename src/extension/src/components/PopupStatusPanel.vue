<script setup lang="ts">
import { computed, shallowRef, watch } from 'vue'
import { browser } from 'wxt/browser'
import ActionButton from '@/components/ActionButton.vue'
import RecentActivityList from '@/components/RecentActivityList.vue'
import type { BackgroundAction } from '@/composables/useExtensionStatus'
import { isOutboxFull } from '@/lib/extensionStatus'
import type { CurrentTabStatus, ExtensionStatus, PassiveTabOffReason } from '@/lib/extensionStatus'
import { domainRuleModes, parseRuleDomain } from '@/lib/passiveCapturePolicy'
import { parseServerOrigin } from '@/lib/serverOrigin'
import {
  describeDelivery,
  describePassiveOffReason,
  describeSyncHealth,
  domainRuleModeLabels,
  formatCaptureCount,
  formatRelativeTime,
  syncHealthOf,
} from '@/lib/statusText'
import type { SyncHealth } from '@/lib/statusText'
import { websiteAccessOrigins } from '@/lib/websiteAccess'

/**
 * Status overview at the top of the popup: sync health, the pause switch, passive capture status
 * for the current page (with a site rule picker), one actionable alert when attention is needed,
 * today's counts, recent captures, and the last sync time. Every change goes through the same
 * background requests that settings use.
 */
const props = defineProps<{
  status: ExtensionStatus
  /** Passive capture status of the tab the popup opened on. Null hides the page card. */
  tabStatus: CurrentTabStatus | null
  isBusy: boolean
  act: BackgroundAction
}>()

const emit = defineEmits<{ openSettings: [] }>()

/** Inline fix offered by the popup's alert banner. */
type AlertAction = 'send-now' | 'server-access' | 'website-access' | 'open-settings'

/** Actionable problem highlighted in the popup, paired with its fix. */
interface StatusAlert {
  text: string
  action: AlertAction
}

/** Tailwind classes for the sync health pill and its status dot. */
interface SyncHealthStyle {
  pill: string
  dot: string
}

/** Maximum recent captures listed in the popup. Settings shows the full log. */
const popupActivityLimit = 5

/**
 * Skip reasons where no domain rule can apply: either there is no web host or policy skips the
 * page before domain rules run.
 */
const ruleUnavailableReasons: ReadonlySet<PassiveTabOffReason> = new Set([
  'not-paired',
  'private-tab',
  'unsupported-url',
  'local-network',
  'violet-server',
  'settings-unavailable',
])

/** Built-in sensitive-site exclusions that still skip the page regardless of any host rule. */
const builtInExclusionReasons: ReadonlySet<PassiveTabOffReason> = new Set([
  'sign-in',
  'webmail',
  'banking',
])

/** Pill and dot color classes for each sync health state. */
const syncHealthStyles: Record<SyncHealth, SyncHealthStyle> = {
  synced: {
    pill: 'border-green-300 bg-green-50 text-green-900 dark:border-green-900 dark:bg-green-950 dark:text-green-200',
    dot: 'bg-green-600',
  },
  syncing: {
    pill: 'border-violet-300 bg-violet-50 text-violet-900 dark:border-violet-900 dark:bg-violet-950 dark:text-violet-200',
    dot: 'bg-violet-600 motion-safe:animate-pulse',
  },
  retrying: {
    pill: 'border-amber-300 bg-amber-50 text-amber-900 dark:border-amber-900 dark:bg-amber-950 dark:text-amber-200',
    dot: 'bg-amber-500',
  },
  offline: {
    pill: 'border-amber-300 bg-amber-50 text-amber-900 dark:border-amber-900 dark:bg-amber-950 dark:text-amber-200',
    dot: 'bg-amber-500',
  },
  attention: {
    pill: 'border-red-300 bg-red-50 text-red-900 dark:border-red-900 dark:bg-red-950 dark:text-red-200',
    dot: 'bg-red-600',
  },
  'token-rejected': {
    pill: 'border-red-300 bg-red-50 text-red-900 dark:border-red-900 dark:bg-red-950 dark:text-red-200',
    dot: 'bg-red-600',
  },
  'awaiting-approval': {
    pill: 'border-neutral-300 bg-neutral-50 text-neutral-800 dark:border-neutral-700 dark:bg-neutral-800 dark:text-neutral-200',
    dot: 'bg-neutral-500',
  },
  'not-connected': {
    pill: 'border-neutral-300 bg-neutral-50 text-neutral-800 dark:border-neutral-700 dark:bg-neutral-800 dark:text-neutral-200',
    dot: 'bg-neutral-500',
  },
}

const referenceTime = shallowRef(Date.now())
const accessError = shallowRef('')
const isActivityOpen = shallowRef(false)

const connection = computed(() => props.status.connection)
const syncHealth = computed(() => syncHealthOf(props.status))
const activeAlert = computed(() => resolveStatusAlert(props.status))
const pageSummary = computed(() =>
  props.tabStatus === null ? '' : describeCurrentPage(props.tabStatus),
)

/** Host name eligible for a quick domain rule from the popup, or null when none applies. */
const ruleHost = computed(() => {
  const tab = props.tabStatus
  if (tab === null || tab.host === null || parseRuleDomain(tab.host) !== tab.host) {
    return null
  }
  if (tab.capture === 'none' && ruleUnavailableReasons.has(tab.reason)) {
    return null
  }
  return tab.host
})

/** Rule set on a parent domain that currently governs this page, or null when the host decides. */
const parentRule = computed(() => {
  const tab = props.tabStatus
  if (tab === null || tab.effectiveRule === null || tab.effectiveRule.domain === tab.host) {
    return null
  }
  return tab.effectiveRule
})

/** Label for the picker's "no rule on this host" option, naming any active parent rule. */
const inheritedRuleLabel = computed(() =>
  parentRule.value === null
    ? 'No rule: pages and images'
    : `Same as ${parentRule.value.domain} (${domainRuleModeLabels[parentRule.value.mode]})`,
)

const isBuiltInExclusion = computed(
  () => props.tabStatus?.capture === 'none' && builtInExclusionReasons.has(props.tabStatus.reason),
)

/** Pages and images queued today across Stream and Vault, plus captures waiting to send. */
const todayCounters = computed(() => {
  const { stream, vault } = props.status.metrics.today.queued
  const pageCount = stream.webpage + vault.webpage
  const imageCount = stream.image + vault.image
  return [
    { id: 'pages', count: pageCount, label: pageCount === 1 ? 'page today' : 'pages today' },
    { id: 'images', count: imageCount, label: imageCount === 1 ? 'image today' : 'images today' },
    { id: 'pending', count: props.status.outbox.pending, label: 'waiting to send' },
  ]
})

const recentItems = computed(() => props.status.metrics.recent.slice(0, popupActivityLimit))
const lastDeliveredAt = computed(() => props.status.metrics.lastDeliveredAt)

// Relative timestamps count from the latest status snapshot, which refreshes every few seconds.
watch(
  () => props.status,
  () => {
    referenceTime.value = Date.now()
  },
)

// Clear any permission-denial message once the alert it belonged to changes or clears.
watch(
  () => activeAlert.value?.action,
  () => {
    accessError.value = ''
  },
)

/** Pauses or resumes passive capture, restoring the switch position if the request fails. */
async function setPassiveCaptureEnabled(event: Event) {
  const input = event.target as HTMLInputElement
  if (!(await props.act({ type: 'passive/set-paused', paused: !input.checked }))) {
    input.checked = !props.status.passiveCapture.paused
  }
}

/**
 * Sets or clears the exact-host rule for the current tab, restoring the previous selection if
 * the request fails.
 */
async function updateHostRule(event: Event) {
  const host = ruleHost.value
  if (host === null) {
    return
  }
  const select = event.target as HTMLSelectElement
  const mode = domainRuleModes.find((candidate) => candidate === select.value)
  const isSaved =
    mode === undefined
      ? await props.act({ type: 'passive/remove-rule', domain: host })
      : await props.act({ type: 'passive/set-rule', domain: host, mode })
  if (!isSaved) {
    select.value = props.tabStatus?.exactHostRule?.mode ?? ''
  }
}

/** Requests website access directly from the click handler, refreshes status, and reports denial. */
async function allowWebsiteAccess() {
  accessError.value = ''
  const isGranted = await requestOriginAccess(websiteAccessOrigins)
  await props.act({ type: 'status' })
  if (!isGranted && !props.status.websiteAccess) {
    accessError.value = 'The browser didn’t allow access to websites, so passive capture stays off.'
  }
}

/** Requests access to the paired server origin from the click handler, then triggers delivery. */
async function allowServerAccess() {
  accessError.value = ''
  const parsed = connection.value ? parseServerOrigin(connection.value.serverOrigin) : null
  if (!parsed?.ok) {
    return
  }
  if (await requestOriginAccess([parsed.server.permissionPattern])) {
    await props.act({ type: 'outbox/deliver' })
  } else {
    accessError.value = 'The browser didn’t allow access to the server, so captures stay queued.'
  }
}

/** Tracks whether the recent-activity disclosure is open so collapsed rows stay unmounted. */
function onActivityToggle(event: Event) {
  isActivityOpen.value = (event.target as HTMLDetailsElement).open
}

/**
 * Requests optional origin permissions. Must run before any prior `await` so Firefox keeps the
 * user gesture.
 */
async function requestOriginAccess(origins: string[]): Promise<boolean> {
  try {
    return await browser.permissions.request({ origins })
  } catch {
    return false
  }
}

/** Summarizes passive capture state for the current tab in one sentence. */
function describeCurrentPage(tab: CurrentTabStatus): string {
  if (tab.capture === 'none') {
    // The alert banner already explains missing website access and offers the fix.
    return tab.reason === 'website-access-missing'
      ? 'Not captured until you allow access to websites.'
      : describePassiveOffReason(tab.reason)
  }
  if (tab.progress === null) {
    return 'Passive capture is on for this page.'
  }
  if (tab.progress.phase === 'observing') {
    return 'Observing. The page is captured once you’ve read it for 10 seconds.'
  }
  const imageCount = tab.progress.imagesCaptured
  if (imageCount === 0) {
    return 'Captured for Stream.'
  }
  return `Captured for Stream, plus ${imageCount === 1 ? '1 image' : `${imageCount} images`}.`
}

/** Picks the highest-priority problem the owner can act on, matching toolbar badge priority. */
function resolveStatusAlert(status: ExtensionStatus): StatusAlert | null {
  if (status.connection === null) {
    return status.issue === null
      ? null
      : {
          text: 'The server no longer accepts this browser. Pair again in settings.',
          action: 'open-settings',
        }
  }
  if (status.delivery !== null) {
    return {
      text: describeDelivery(status.delivery),
      action: status.delivery.problem === 'permission-missing' ? 'server-access' : 'send-now',
    }
  }
  const quarantinedCount = status.outbox.quarantined.reduce(
    (total, group) => total + group.count,
    0,
  )
  if (quarantinedCount > 0) {
    return {
      text: `The server refused ${formatCaptureCount(quarantinedCount)}. Review them in settings.`,
      action: 'open-settings',
    }
  }
  if (isOutboxFull(status.outbox)) {
    return {
      text: 'The outbox is full. New captures are refused until queued ones are sent or discarded.',
      action: 'open-settings',
    }
  }
  if (!status.passiveCapture.paused && !status.websiteAccess) {
    return { text: describePassiveOffReason('website-access-missing'), action: 'website-access' }
  }
  return null
}
</script>

<template>
  <section aria-label="Sync status" class="flex flex-col gap-3">
    <div class="flex flex-wrap items-center justify-between gap-3">
      <p
        role="status"
        class="inline-flex items-center gap-1.5 rounded-full border px-2.5 py-0.5 text-xs font-medium"
        :class="syncHealthStyles[syncHealth].pill"
      >
        <span
          aria-hidden="true"
          class="size-2 shrink-0 rounded-full"
          :class="syncHealthStyles[syncHealth].dot"
        />
        {{ describeSyncHealth(syncHealth) }}
      </p>
      <label
        v-if="connection"
        for="popup-passive-capture"
        class="flex min-h-9 items-center gap-2 text-sm font-medium"
      >
        <span>Passive capture</span>
        <span class="relative inline-flex h-5 w-9 shrink-0">
          <input
            id="popup-passive-capture"
            name="popup-passive-capture"
            type="checkbox"
            role="switch"
            :checked="!status.passiveCapture.paused"
            :disabled="isBusy"
            class="peer absolute inset-0 m-0 cursor-pointer appearance-none rounded-full bg-neutral-300 outline-none checked:bg-violet-600 focus-visible:ring-3 focus-visible:ring-violet-500/50 disabled:cursor-not-allowed disabled:opacity-50 dark:bg-neutral-600 dark:checked:bg-violet-500 motion-safe:transition-colors"
            @change="setPassiveCaptureEnabled"
          />
          <span
            aria-hidden="true"
            class="pointer-events-none absolute top-0.5 left-0.5 size-4 rounded-full bg-white shadow-sm peer-checked:translate-x-4 motion-safe:transition-transform motion-safe:duration-150 motion-safe:ease-[cubic-bezier(0.22,1,0.36,1)]"
          />
        </span>
      </label>
    </div>

    <p v-if="connection" class="text-xs break-all text-neutral-600 dark:text-neutral-400">
      Connected to <span translate="no">{{ connection.serverOrigin }}</span>
    </p>
    <p v-else-if="status.pairing" class="text-sm text-pretty">
      Approve this browser in Violet to finish pairing.
    </p>
    <p v-else-if="!status.issue" class="text-sm text-pretty">
      Pair this browser with your Violet server in settings to start saving.
    </p>

    <Transition
      enter-from-class="opacity-0"
      leave-to-class="opacity-0"
      enter-active-class="motion-safe:transition-opacity motion-safe:duration-200 motion-safe:ease-out"
      leave-active-class="motion-safe:transition-opacity motion-safe:duration-100"
    >
      <div
        v-if="activeAlert"
        role="alert"
        class="flex flex-col gap-2 rounded-lg border border-amber-300 bg-amber-50 px-3 py-2 text-sm text-amber-950 dark:border-amber-800 dark:bg-amber-950 dark:text-amber-100"
      >
        <p class="text-pretty">{{ activeAlert.text }}</p>
        <div class="flex flex-wrap gap-2">
          <ActionButton
            v-if="activeAlert.action === 'send-now'"
            :disabled="isBusy"
            @click="act({ type: 'outbox/deliver' })"
          >
            Send now
          </ActionButton>
          <ActionButton
            v-else-if="activeAlert.action === 'website-access'"
            :disabled="isBusy"
            @click="allowWebsiteAccess"
          >
            Allow access
          </ActionButton>
          <ActionButton
            v-else-if="activeAlert.action === 'server-access'"
            :disabled="isBusy"
            @click="allowServerAccess"
          >
            Allow access
          </ActionButton>
          <ActionButton v-else @click="emit('openSettings')">Open settings</ActionButton>
        </div>
        <p v-if="accessError" class="text-pretty text-red-800 dark:text-red-300">
          {{ accessError }}
        </p>
      </div>
    </Transition>

    <section
      v-if="connection && tabStatus"
      aria-labelledby="popup-page-heading"
      class="flex flex-col gap-2 rounded-lg border border-neutral-200 p-3 dark:border-neutral-800"
    >
      <div class="flex min-w-0 items-baseline justify-between gap-2">
        <h2 id="popup-page-heading" class="shrink-0 text-sm font-semibold">This page</h2>
        <span
          v-if="tabStatus.host"
          class="min-w-0 truncate text-xs text-neutral-600 dark:text-neutral-400"
          translate="no"
        >
          {{ tabStatus.host }}
        </span>
      </div>
      <p class="text-sm text-pretty">{{ pageSummary }}</p>
      <p
        v-if="tabStatus.capture === 'pages'"
        class="text-xs text-pretty text-neutral-600 dark:text-neutral-400"
      >
        Images aren’t captured on this site.
      </p>
      <div v-if="ruleHost" class="flex flex-col gap-1.5">
        <label for="popup-site-rule" class="text-xs font-medium">
          Rule for <span translate="no">{{ ruleHost }}</span>
        </label>
        <select
          id="popup-site-rule"
          name="popup-site-rule"
          :value="tabStatus.exactHostRule?.mode ?? ''"
          :disabled="isBusy"
          class="h-9 w-full rounded-lg border border-neutral-400 bg-white px-2 text-sm text-neutral-900 outline-none focus-visible:ring-3 focus-visible:ring-violet-500/50 disabled:opacity-50 dark:border-neutral-600 dark:bg-neutral-900 dark:text-neutral-100"
          @change="updateHostRule"
        >
          <option value="">{{ inheritedRuleLabel }}</option>
          <option v-for="mode in domainRuleModes" :key="mode" :value="mode">
            {{ domainRuleModeLabels[mode] }}
          </option>
        </select>
        <p
          v-if="parentRule?.mode === 'block'"
          class="text-xs text-pretty text-neutral-600 dark:text-neutral-400"
        >
          The Block Domain rule for <span translate="no">{{ parentRule.domain }}</span> covers this
          site and wins over the rule here. Change it in settings.
        </p>
        <p
          v-if="isBuiltInExclusion"
          class="text-xs text-pretty text-neutral-600 dark:text-neutral-400"
        >
          Domain rules can’t turn this check off.
        </p>
      </div>
    </section>

    <template v-if="connection">
      <ul role="list" aria-label="Today" class="grid grid-cols-3 gap-2">
        <li
          v-for="counter in todayCounters"
          :key="counter.id"
          class="flex flex-col rounded-lg bg-neutral-100 px-3 py-2 dark:bg-neutral-800"
        >
          <span class="text-lg font-semibold tabular-nums">{{ counter.count }}</span>{{ ' '
          }}<span class="text-xs text-neutral-600 dark:text-neutral-400">{{ counter.label }}</span>
        </li>
      </ul>

      <details class="group" @toggle="onActivityToggle">
        <summary
          class="flex cursor-pointer list-none items-center gap-1.5 rounded text-sm font-medium outline-none focus-visible:ring-3 focus-visible:ring-violet-500/50 [&::-webkit-details-marker]:hidden"
        >
          <svg
            aria-hidden="true"
            viewBox="0 0 16 16"
            class="size-4 shrink-0 -rotate-90 group-open:rotate-0 motion-safe:transition-transform motion-safe:duration-150 motion-safe:ease-[cubic-bezier(0.22,1,0.36,1)]"
          >
            <path
              d="M4 6l4 4 4-4"
              fill="none"
              stroke="currentColor"
              stroke-width="1.5"
              stroke-linecap="round"
              stroke-linejoin="round"
            />
          </svg>
          Recent activity ({{ recentItems.length }})
        </summary>
        <div v-if="isActivityOpen" class="pt-2">
          <RecentActivityList :items="recentItems" :now="referenceTime" compact />
        </div>
      </details>

      <p class="text-xs text-neutral-600 dark:text-neutral-400">
        <template v-if="lastDeliveredAt !== null">
          Last synced
          <time :datetime="new Date(lastDeliveredAt).toISOString()">
            {{ formatRelativeTime(lastDeliveredAt, referenceTime) }}
          </time>
        </template>
        <template v-else>Nothing synced yet</template>
      </p>
    </template>
  </section>
</template>
