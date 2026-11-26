<script setup lang="ts">
import { computed, nextTick, onBeforeUnmount, shallowRef, useTemplateRef, watch } from 'vue'
import { browser } from 'wxt/browser'
import ActionButton from '@/components/ActionButton.vue'
import ConfirmButton from '@/components/ConfirmButton.vue'
import type { BackgroundAction } from '@/composables/useExtensionStatus'
import type { ExtensionStatus } from '@/lib/extensionStatus'
import {
  defaultDeviceName,
  isDeviceToken,
  maxDeviceNameLength,
  readDeviceName,
} from '@/lib/pairingInput'
import { parseServerOrigin } from '@/lib/serverOrigin'
import { describeProblem, formatDateTime, formatTime } from '@/lib/statusText'

/** Pairing form, pending approval and paired server details for the settings page. */
const props = defineProps<{
  status: ExtensionStatus
  isBusy: boolean
  act: BackgroundAction
}>()

const serverUrl = shallowRef(props.status.issue?.serverOrigin ?? '')
const deviceName = shallowRef(defaultDeviceName())
const method = shallowRef<'pair' | 'token'>('pair')
const token = shallowRef('')
const isTokenVisible = shallowRef(false)
const copyFeedback = shallowRef('')
let copyResetTimer: ReturnType<typeof setTimeout> | undefined
const errors = shallowRef<{ serverUrl?: string; deviceName?: string; token?: string }>({})

const serverInput = useTemplateRef<HTMLInputElement>('serverInput')
const nameInput = useTemplateRef<HTMLInputElement>('nameInput')
const tokenInput = useTemplateRef<HTMLInputElement>('tokenInput')
const heading = useTemplateRef<HTMLHeadingElement>('heading')

const view = computed(() =>
  props.status.connection ? 'connected' : props.status.pairing ? 'pending' : 'form',
)

// Move focus to the new heading when the panel switches between form, approval and details.
watch(view, async () => {
  await nextTick()
  heading.value?.focus()
})

/**
 * Checks the form, asks the browser for access to the one server origin, then hands the
 * request to the background. The permission request comes before any `await`, because
 * Firefox only shows the prompt while the click is still being handled.
 */
async function connect() {
  const parsed = parseServerOrigin(serverUrl.value)
  const name = readDeviceName(deviceName.value)
  const nextErrors: typeof errors.value = {}
  if (!parsed.ok) {
    nextErrors.serverUrl = parsed.message
  }
  if (name === null) {
    nextErrors.deviceName = describeProblem('invalid-name', null)
  }
  if (method.value === 'token' && !isDeviceToken(token.value.trim())) {
    nextErrors.token = describeProblem('invalid-token', null)
  }
  errors.value = nextErrors
  if (!parsed.ok || name === null || nextErrors.token !== undefined) {
    const firstInvalid = nextErrors.serverUrl
      ? serverInput.value
      : nextErrors.deviceName
        ? nameInput.value
        : tokenInput.value
    firstInvalid?.focus()
    return
  }
  const granted = await browser.permissions.request({
    origins: [parsed.server.permissionPattern],
  })
  if (!granted) {
    errors.value = {
      serverUrl: `Allow access to ${parsed.server.origin} so the extension can reach your server.`,
    }
    serverInput.value?.focus()
    return
  }
  const succeeded = await props.act(
    method.value === 'pair'
      ? { type: 'pairing/start', serverUrl: parsed.server.origin, deviceName: name }
      : {
          type: 'token/save',
          serverUrl: parsed.server.origin,
          deviceName: name,
          token: token.value,
        },
  )
  if (succeeded) {
    token.value = ''
    isTokenVisible.value = false
  }
}

/** Clears a field's error once the owner edits it. */
function clearError(field: keyof typeof errors.value) {
  if (errors.value[field] !== undefined) {
    errors.value = { ...errors.value, [field]: undefined }
  }
}

/** Copies the pending approval code for pasting into Violet when the owner signed in elsewhere. */
async function copyApprovalCode(code: string) {
  clearTimeout(copyResetTimer)
  try {
    await navigator.clipboard.writeText(code)
    copyFeedback.value = 'Copied'
  } catch {
    copyFeedback.value = 'Copy failed'
  }
  copyResetTimer = setTimeout(() => {
    copyFeedback.value = ''
  }, 2_000)
}

onBeforeUnmount(() => clearTimeout(copyResetTimer))
</script>

<template>
  <section aria-labelledby="connection-heading" class="flex flex-col gap-4">
    <Transition
      mode="out-in"
      enter-from-class="opacity-0"
      leave-to-class="opacity-0"
      enter-active-class="motion-safe:transition-opacity motion-safe:duration-200 motion-safe:ease-out"
      leave-active-class="motion-safe:transition-opacity motion-safe:duration-100"
    >
      <div
        v-if="view === 'connected' && status.connection"
        key="connected"
        class="flex flex-col gap-4"
      >
        <h2
          id="connection-heading"
          ref="heading"
          tabindex="-1"
          class="text-base font-semibold outline-none"
        >
          Connected server
        </h2>
        <dl class="grid grid-cols-[auto_1fr] gap-x-4 gap-y-2 text-sm">
          <dt class="text-neutral-600 dark:text-neutral-400">Server</dt>
          <dd class="min-w-0 break-words" translate="no">{{ status.connection.serverOrigin }}</dd>
          <dt class="text-neutral-600 dark:text-neutral-400">Device name</dt>
          <dd class="min-w-0 break-words">{{ status.connection.deviceName }}</dd>
          <dt class="text-neutral-600 dark:text-neutral-400">Connected</dt>
          <dd>{{ formatDateTime(status.connection.connectedAt) }}</dd>
        </dl>
        <p class="text-sm text-pretty text-neutral-600 dark:text-neutral-400">
          Disconnecting deletes this browser’s token. Revoke the device in Violet’s settings too.
          Captures that haven’t been sent stay in this browser until you send or discard them.
        </p>
        <div class="flex flex-wrap gap-2">
          <ConfirmButton
            title="Disconnect from this server?"
            description="The extension deletes its token and stops sending captures. You’ll need to pair again to reconnect."
            confirm-label="Disconnect"
            :disabled="isBusy"
            @confirm="act({ type: 'disconnect' })"
          >
            Disconnect
          </ConfirmButton>
        </div>
      </div>

      <div
        v-else-if="view === 'pending' && status.pairing"
        key="pending"
        class="flex flex-col gap-4"
      >
        <h2
          id="connection-heading"
          ref="heading"
          tabindex="-1"
          class="text-base font-semibold outline-none"
        >
          Approve this browser in Violet
        </h2>
        <p class="text-sm text-pretty text-neutral-600 dark:text-neutral-400">
          A tab opened at <span translate="no">{{ status.pairing.serverOrigin }}</span>. Sign in if
          asked, check that the code there matches this one, and approve. The request expires at
          {{ formatTime(status.pairing.expiresAt) }}.
        </p>
        <div class="flex flex-col gap-1 text-sm">
          <span class="text-neutral-600 dark:text-neutral-400">Pairing code</span>
          <div class="flex items-center gap-2">
            <code
              class="min-w-0 flex-1 rounded-lg bg-neutral-100 px-3 py-2 font-mono text-sm break-all select-all dark:bg-neutral-800"
              translate="no"
              >{{ status.pairing.approvalCode }}</code
            >
            <ActionButton @click="copyApprovalCode(status.pairing.approvalCode)">
              {{ copyFeedback === 'Copied' ? 'Copied' : 'Copy' }}
              <span class="sr-only">pairing code</span>
            </ActionButton>
          </div>
          <p
            role="status"
            aria-live="polite"
            class="text-neutral-600 empty:hidden dark:text-neutral-400"
          >
            {{ copyFeedback }}
          </p>
        </div>
        <p class="text-sm">Waiting for approval…</p>
        <div class="flex flex-wrap gap-2">
          <ActionButton :disabled="isBusy" @click="act({ type: 'pairing/open-approval' })">
            Open approval page
          </ActionButton>
          <ActionButton :disabled="isBusy" @click="act({ type: 'pairing/cancel' })">
            Cancel pairing
          </ActionButton>
        </div>
      </div>

      <form
        v-else
        key="form"
        method="post"
        novalidate
        aria-labelledby="connection-heading"
        class="flex flex-col gap-5"
        @submit.prevent="connect"
      >
        <h2
          id="connection-heading"
          ref="heading"
          tabindex="-1"
          class="text-base font-semibold outline-none"
        >
          Connect to your server
        </h2>
        <p
          v-if="status.issue"
          class="rounded-lg border border-amber-300 bg-amber-50 px-3 py-2 text-sm text-pretty text-amber-900 dark:border-amber-800 dark:bg-amber-950 dark:text-amber-200"
        >
          <span translate="no">{{ status.issue.serverOrigin }}</span> no longer accepts this
          browser’s token, so the extension stopped sending captures and deleted the token. Pair
          again to continue.
        </p>

        <div class="flex flex-col gap-1.5">
          <label for="server-url" class="text-sm font-medium">Server address</label>
          <p id="server-url-hint" class="text-sm text-neutral-600 dark:text-neutral-400">
            The HTTPS address you use to open Violet. The browser asks you to allow access to it.
          </p>
          <input
            id="server-url"
            ref="serverInput"
            v-model="serverUrl"
            name="server-url"
            type="text"
            inputmode="url"
            autocomplete="url"
            autocapitalize="none"
            autocorrect="off"
            spellcheck="false"
            enterkeyhint="next"
            required
            placeholder="https://violet.example.net…"
            :aria-invalid="errors.serverUrl ? 'true' : undefined"
            :aria-describedby="
              errors.serverUrl ? 'server-url-hint server-url-error' : 'server-url-hint'
            "
            class="h-10 rounded-lg border border-neutral-400 bg-transparent px-3 text-base outline-none focus-visible:ring-3 focus-visible:ring-violet-500/50 aria-invalid:border-red-600 dark:border-neutral-600"
            @input="clearError('serverUrl')"
          />
          <p
            v-if="errors.serverUrl"
            id="server-url-error"
            class="text-sm text-red-700 dark:text-red-400"
          >
            {{ errors.serverUrl }}
          </p>
        </div>

        <div class="flex flex-col gap-1.5">
          <label for="device-name" class="text-sm font-medium">Device name</label>
          <p id="device-name-hint" class="text-sm text-neutral-600 dark:text-neutral-400">
            Shown in Violet’s list of paired devices.
          </p>
          <input
            id="device-name"
            ref="nameInput"
            v-model="deviceName"
            name="device-name"
            type="text"
            autocomplete="off"
            :maxlength="maxDeviceNameLength"
            required
            :aria-invalid="errors.deviceName ? 'true' : undefined"
            :aria-describedby="
              errors.deviceName ? 'device-name-hint device-name-error' : 'device-name-hint'
            "
            class="h-10 rounded-lg border border-neutral-400 bg-transparent px-3 text-base outline-none focus-visible:ring-3 focus-visible:ring-violet-500/50 aria-invalid:border-red-600 dark:border-neutral-600"
            @input="clearError('deviceName')"
          />
          <p
            v-if="errors.deviceName"
            id="device-name-error"
            class="text-sm text-red-700 dark:text-red-400"
          >
            {{ errors.deviceName }}
          </p>
        </div>

        <fieldset class="flex flex-col gap-2">
          <legend class="pb-2 text-sm font-medium">How to connect</legend>
          <label class="flex items-center gap-2 text-sm">
            <input
              id="method-pair"
              v-model="method"
              type="radio"
              name="method"
              value="pair"
              class="size-4 shrink-0 accent-violet-600"
            />
            <span>
              Approve in Violet
              <span class="text-neutral-600 dark:text-neutral-400">(recommended)</span>
            </span>
          </label>
          <label class="flex items-center gap-2 text-sm">
            <input
              id="method-token"
              v-model="method"
              type="radio"
              name="method"
              value="token"
              class="size-4 shrink-0 accent-violet-600"
            />
            <span>Paste a token created in Violet’s settings</span>
          </label>
        </fieldset>

        <div v-if="method === 'token'" class="flex flex-col gap-1.5">
          <label for="device-token" class="text-sm font-medium">Device token</label>
          <p id="device-token-hint" class="text-sm text-neutral-600 dark:text-neutral-400">
            The extension checks the token with the server before saving it in this browser.
          </p>
          <div class="flex items-center gap-2">
            <input
              id="device-token"
              ref="tokenInput"
              v-model="token"
              name="device-token"
              :type="isTokenVisible ? 'text' : 'password'"
              autocomplete="off"
              autocapitalize="none"
              autocorrect="off"
              spellcheck="false"
              enterkeyhint="done"
              required
              :aria-invalid="errors.token ? 'true' : undefined"
              :aria-describedby="
                errors.token ? 'device-token-hint device-token-error' : 'device-token-hint'
              "
              class="h-10 min-w-0 flex-1 rounded-lg border border-neutral-400 bg-transparent px-3 font-mono text-base outline-none focus-visible:ring-3 focus-visible:ring-violet-500/50 aria-invalid:border-red-600 dark:border-neutral-600"
              @input="clearError('token')"
            />
            <ActionButton
              aria-controls="device-token"
              :aria-pressed="isTokenVisible"
              @click="isTokenVisible = !isTokenVisible"
            >
              {{ isTokenVisible ? 'Hide' : 'Show' }} <span class="sr-only">device token</span>
            </ActionButton>
          </div>
          <p
            v-if="errors.token"
            id="device-token-error"
            class="text-sm text-red-700 dark:text-red-400"
          >
            {{ errors.token }}
          </p>
        </div>

        <div class="flex flex-wrap gap-2">
          <ActionButton type="submit" variant="primary" :disabled="isBusy">
            <template v-if="isBusy">{{
              method === 'pair' ? 'Pairing…' : 'Checking token…'
            }}</template>
            <template v-else>{{
              method === 'pair' ? 'Pair with server' : 'Verify and save token'
            }}</template>
          </ActionButton>
        </div>
      </form>
    </Transition>
  </section>
</template>
