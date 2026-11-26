<script setup lang="ts">
import { computed, nextTick, shallowRef, useTemplateRef } from 'vue'
import { browser } from 'wxt/browser'
import ActionButton from '@/components/ActionButton.vue'
import type { BackgroundAction } from '@/composables/useExtensionStatus'
import type { ExtensionStatus } from '@/lib/extensionStatus'
import { domainRuleModes, parseRuleDomain } from '@/lib/passiveCapturePolicy'
import type { DomainRuleMode } from '@/lib/passiveCapturePolicy'
import { describeProblem } from '@/lib/statusText'
import { websiteAccessOrigins } from '@/lib/websiteAccess'

/**
 * Settings for Mode 1 passive capture: the browser's website access grant, the global pause,
 * the built-in exclusions and the owner's per-domain rules. Rule and pause changes go to the
 * background, which stores them; the website grant is asked for and removed here, from a click.
 */
const props = defineProps<{
  status: ExtensionStatus
  isBusy: boolean
  act: BackgroundAction
}>()

const modeLabels: Record<DomainRuleMode, string> = {
  'always-stream': 'Always Stream: pages and images',
  'pages-only': 'Pages Only: pages, no images',
  block: 'Block Domain: nothing',
}

const settings = computed(() => props.status.passiveCapture)
const newDomain = shallowRef('')
const newMode = shallowRef<DomainRuleMode>('block')
const domainError = shallowRef('')
const domainInput = useTemplateRef<HTMLInputElement>('domainInput')
const accessError = shallowRef('')

/**
 * Asks the browser for access to websites. The request comes before any other `await`, because
 * Firefox only shows the prompt while the click is still being handled.
 */
async function allowWebsiteAccess() {
  accessError.value = ''
  let granted = false
  try {
    granted = await browser.permissions.request({ origins: websiteAccessOrigins })
  } catch {
    granted = false
  }
  if (!granted) {
    accessError.value = 'The browser didn’t allow access to websites, so passive capture stays off.'
  }
  await props.act({ type: 'status' })
}

/** Gives the website grant back to the browser. Passive capture stops in every tab. */
async function removeWebsiteAccess() {
  accessError.value = ''
  try {
    await browser.permissions.remove({ origins: websiteAccessOrigins })
  } catch {
    accessError.value = 'The browser didn’t remove access to websites. Try again.'
  }
  await props.act({ type: 'status' })
}

/** Pauses or resumes capture, putting the switch back if the background did not answer. */
async function setPaused(event: Event) {
  const input = event.target as HTMLInputElement
  if (!(await props.act({ type: 'passive/set-paused', paused: input.checked }))) {
    input.checked = settings.value.paused
  }
}

/** Checks the typed domain, then adds its rule or changes the existing one. */
async function addRule() {
  if (parseRuleDomain(newDomain.value) === null) {
    domainError.value = describeProblem('invalid-domain', null)
    domainInput.value?.focus()
    return
  }
  if (await props.act({ type: 'passive/set-rule', domain: newDomain.value, mode: newMode.value })) {
    newDomain.value = ''
  }
}

/** Changes the mode of an existing rule from its row, putting the choice back on failure. */
async function changeRule(domain: string, event: Event) {
  const select = event.target as HTMLSelectElement
  if (
    !(await props.act({ type: 'passive/set-rule', domain, mode: select.value as DomainRuleMode }))
  ) {
    select.value = settings.value.rules.find((rule) => rule.domain === domain)?.mode ?? select.value
  }
}

/** Removes a rule and returns focus to the domain field, since its row disappears. */
async function removeRule(domain: string) {
  await props.act({ type: 'passive/remove-rule', domain })
  await nextTick()
  domainInput.value?.focus()
}
</script>

<template>
  <section aria-labelledby="passive-heading" class="flex flex-col gap-4">
    <h2 id="passive-heading" class="text-base font-semibold">Passive capture</h2>
    <p class="text-sm text-pretty text-neutral-600 dark:text-neutral-400">
      While this browser is paired, Violet saves pages you read for 10 seconds and large images you
      look at to Stream, where they expire unless you keep them.
    </p>
    <p v-if="!status.connection" class="text-sm text-pretty">
      Passive capture starts once this browser is paired.
    </p>

    <div class="flex flex-col gap-2">
      <h3 id="website-access-heading" class="text-sm font-semibold">Website access</h3>
      <p class="text-sm text-pretty text-neutral-600 dark:text-neutral-400">
        <template v-if="status.websiteAccess">
          Your browser lets Violet read the websites you visit. Violet opens a page only after the
          checks on this page allow it, and sends what it saves only to your Violet server.
        </template>
        <template v-else>
          Passive capture needs your browser’s permission to read the websites you visit. Until you
          allow it, nothing is captured passively, whatever the switch below says.
        </template>
      </p>
      <div class="flex flex-wrap gap-2">
        <ActionButton
          v-if="!status.websiteAccess"
          variant="primary"
          :disabled="isBusy"
          @click="allowWebsiteAccess"
        >
          Allow access to websites
        </ActionButton>
        <ActionButton v-else :disabled="isBusy" @click="removeWebsiteAccess">
          Remove website access
        </ActionButton>
      </div>
      <p v-if="accessError" role="alert" class="text-sm text-red-700 dark:text-red-400">
        {{ accessError }}
      </p>
    </div>

    <label for="passive-paused" class="flex min-h-9 items-center gap-3 text-sm font-medium">
      <input
        id="passive-paused"
        name="passive-paused"
        type="checkbox"
        role="switch"
        :checked="settings.paused"
        :disabled="isBusy"
        class="size-4 shrink-0 accent-violet-600 outline-none focus-visible:ring-3 focus-visible:ring-violet-500/50"
        @change="setPaused"
      />
      <span>Pause passive capture everywhere</span>
    </label>

    <div class="flex flex-col gap-2">
      <h3 class="text-sm font-semibold">Always skipped</h3>
      <ul class="flex list-disc flex-col gap-1 ps-5 text-sm">
        <li>Private and incognito windows</li>
        <li>
          Local addresses: <span translate="no">localhost</span>, home and office networks
          (Tailscale addresses too) and names ending in <span translate="no">.local</span>,
          <span translate="no">.lan</span> or <span translate="no">.internal</span>
        </li>
        <li>Your Violet server</li>
        <li>Sign-in, sign-up and password pages</li>
        <li>Webmail</li>
        <li>Banks and payment services</li>
      </ul>
      <p class="text-sm text-pretty text-neutral-600 dark:text-neutral-400">
        The sign-in, webmail and bank checks look for common addresses and can miss a site. Pause
        capture or block the domain below to cover it. Domain rules can’t turn these checks off.
      </p>
    </div>

    <form
      method="post"
      novalidate
      aria-labelledby="domain-rules-heading"
      class="flex flex-col gap-3"
      @submit.prevent="addRule"
    >
      <h3 id="domain-rules-heading" class="text-sm font-semibold">Domain rules</h3>
      <p id="rule-domain-hint" class="text-sm text-pretty text-neutral-600 dark:text-neutral-400">
        A rule covers the domain and its subdomains, and the most specific rule decides. A block on
        a parent domain still applies to every subdomain. International names are shown in their
        <span translate="no">xn--</span> form.
      </p>
      <div class="flex flex-wrap items-end gap-2">
        <div class="flex min-w-48 flex-1 flex-col gap-1.5">
          <label for="rule-domain" class="text-sm font-medium">Domain</label>
          <input
            id="rule-domain"
            ref="domainInput"
            v-model="newDomain"
            name="rule-domain"
            type="text"
            inputmode="url"
            autocomplete="off"
            autocapitalize="none"
            autocorrect="off"
            spellcheck="false"
            enterkeyhint="done"
            placeholder="example.com…"
            :aria-invalid="domainError ? 'true' : undefined"
            :aria-describedby="
              domainError ? 'rule-domain-hint rule-domain-error' : 'rule-domain-hint'
            "
            class="h-10 rounded-lg border border-neutral-400 bg-transparent px-3 text-base outline-none focus-visible:ring-3 focus-visible:ring-violet-500/50 aria-invalid:border-red-600 dark:border-neutral-600"
            @input="domainError = ''"
          />
        </div>
        <div class="flex flex-col gap-1.5">
          <label for="rule-mode" class="text-sm font-medium">Rule</label>
          <select
            id="rule-mode"
            v-model="newMode"
            name="rule-mode"
            class="h-10 rounded-lg border border-neutral-400 bg-white px-2 text-sm text-neutral-900 outline-none focus-visible:ring-3 focus-visible:ring-violet-500/50 dark:border-neutral-600 dark:bg-neutral-900 dark:text-neutral-100"
          >
            <option v-for="mode in domainRuleModes" :key="mode" :value="mode">
              {{ modeLabels[mode] }}
            </option>
          </select>
        </div>
        <ActionButton type="submit" :disabled="isBusy">Add rule</ActionButton>
      </div>
      <p v-if="domainError" id="rule-domain-error" class="text-sm text-red-700 dark:text-red-400">
        {{ domainError }}
      </p>
    </form>

    <p v-if="settings.rules.length === 0" class="text-sm text-neutral-600 dark:text-neutral-400">
      No domain rules yet. Every other site gets pages and images.
    </p>
    <TransitionGroup
      v-else
      tag="ul"
      role="list"
      aria-labelledby="domain-rules-heading"
      class="flex flex-col gap-2"
      enter-from-class="opacity-0"
      leave-to-class="opacity-0"
      enter-active-class="motion-safe:transition-opacity motion-safe:duration-200 motion-safe:ease-out"
      leave-active-class="motion-safe:transition-opacity motion-safe:duration-100"
    >
      <li
        v-for="rule in settings.rules"
        :key="rule.domain"
        class="flex flex-wrap items-center gap-2 rounded-lg border border-neutral-200 px-3 py-2 dark:border-neutral-800"
      >
        <span class="min-w-0 flex-1 text-sm break-all" translate="no">{{ rule.domain }}</span>
        <select
          :value="rule.mode"
          :aria-label="`Rule for ${rule.domain}`"
          :disabled="isBusy"
          class="h-9 rounded-lg border border-neutral-400 bg-white px-2 text-sm text-neutral-900 outline-none focus-visible:ring-3 focus-visible:ring-violet-500/50 dark:border-neutral-600 dark:bg-neutral-900 dark:text-neutral-100"
          @change="changeRule(rule.domain, $event)"
        >
          <option v-for="mode in domainRuleModes" :key="mode" :value="mode">
            {{ modeLabels[mode] }}
          </option>
        </select>
        <ActionButton :disabled="isBusy" @click="removeRule(rule.domain)">
          Remove <span class="sr-only">rule for {{ rule.domain }}</span>
        </ActionButton>
      </li>
    </TransitionGroup>
  </section>
</template>
