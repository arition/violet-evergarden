<script setup lang="ts">
import { CircleAlert, ExternalLink } from '@lucide/vue'
import { unrefElement, useDocumentVisibility, useIntervalFn, useTimeoutPoll } from '@vueuse/core'
import { AnimatePresence, motion } from 'motion-v'
import {
  computed,
  nextTick,
  onBeforeUnmount,
  onMounted,
  shallowRef,
  useId,
  useTemplateRef,
  watch,
} from 'vue'
import CopyableValue from '@/components/CopyableValue.vue'
import PasswordInput from '@/components/PasswordInput.vue'
import TelegramBotUsageGuide from '@/components/settings/TelegramBotUsageGuide.vue'
import {
  AlertDialog,
  AlertDialogCancel,
  AlertDialogContent,
  AlertDialogDescription,
  AlertDialogFooter,
  AlertDialogHeader,
  AlertDialogTitle,
} from '@/components/ui/alert-dialog'
import { Alert, AlertDescription, AlertTitle } from '@/components/ui/alert'
import { Badge } from '@/components/ui/badge'
import { Button } from '@/components/ui/button'
import { FieldDescription, FieldLabel } from '@/components/ui/field'
import { Skeleton } from '@/components/ui/skeleton'
import { describeAuthFailure, unreachableMessage } from '@/lib/authApi'
import { toExternalHref } from '@/lib/externalLink'
import { vFocusOnMount } from '@/lib/focus'
import { formatLibraryDate } from '@/lib/libraryItemText'
import { stepMotion, stepTransition } from '@/lib/motion'
import { readProblemDetail } from '@/lib/ownerApi'
import type { OwnerApiResponse } from '@/lib/ownerApi'
import { describeOwnerFailure } from '@/lib/ownerSession'
import {
  cancelTelegramPairing,
  readTelegramSettings,
  removeTelegramBot,
  saveTelegramBotToken,
  startTelegramPairing,
  unpairTelegramOwner,
} from '@/lib/settingsApi'
import type {
  TelegramBotSettingsView,
  TelegramBotStatus,
  TelegramPairingChallenge,
} from '@/lib/settingsApi'

/** Active network mutation in this section; only one runs at a time. */
type TelegramBotAction = 'save' | 'pair' | 'cancel' | 'unpair' | 'remove'

/** Destructive action that asks for confirmation in a dialog before stopping the bot. */
type ConfirmableBotAction = 'unpair' | 'remove'

/** Confirmation dialog state captured on open so labels stay stable while closing. */
interface PendingConfirmation {
  action: ConfirmableBotAction
  title: string
  description: string
  confirmLabel: string
  busyLabel: string
  cancelLabel: string
}

const emit = defineEmits<{
  /** The browser session ended; the parent should send the owner to sign in. */
  sessionEnded: []
}>()

const pairingPollIntervalMs = 2_500
const countdownTickMs = 1_000
const expiredPairingNotice = 'The pairing code expired. Start pairing again to get a new one.'

/**
 * Matches the `{botId}:{secret}` shape accepted by the server. The request body limit is 1,024
 * bytes, so anything longer cannot be a valid token.
 */
const botTokenPattern = /^[1-9]\d{0,15}:[A-Za-z0-9_-]{1,1000}$/

const statusLabels: Record<TelegramBotStatus, string> = {
  Off: 'Off',
  AwaitingPairing: 'Awaiting pairing',
  Running: 'Running',
  AuthError: 'Auth error',
  Blocked: 'Blocked',
}

const headingId = useId()
const tokenId = useId()
const tokenHintId = useId()
const tokenErrorId = useId()
const tokenFormId = useId()

const loadState = shallowRef<'loading' | 'ready' | 'error'>('loading')
const loadError = shallowRef('')
const settings = shallowRef<TelegramBotSettingsView | null>(null)
const tokenInput = shallowRef('')
const tokenError = shallowRef('')
const isRotatingToken = shallowRef(false)
/** One-time pairing challenge; the server returns the code once, so it lives only in memory. */
const activeChallenge = shallowRef<TelegramPairingChallenge | null>(null)
const pairingNotice = shallowRef('')
const busyAction = shallowRef<TelegramBotAction | null>(null)
const actionError = shallowRef('')
const outcome = shallowRef('')
const pendingConfirmation = shallowRef<PendingConfirmation | null>(null)
const isConfirmOpen = shallowRef(false)
const confirmError = shallowRef('')
const nowMs = shallowRef(Date.now())
const outcomeElement = useTemplateRef<HTMLParagraphElement>('outcomeElement')
const rotateButton = useTemplateRef<InstanceType<typeof Button>>('rotateButton')
const pairingCard = useTemplateRef<HTMLDivElement>('pairingCard')

const botName = computed(() =>
  settings.value?.botUsername ? `@${settings.value.botUsername}` : 'the bot',
)

const statusDetail = computed(() => {
  const view = settings.value
  if (view === null) return ''
  const isOwner = view.management === 'Owner'
  switch (view.status) {
    case 'Off':
      return 'No bot is set up yet.'
    case 'AwaitingPairing':
      return `${botName.value} is waiting for a Telegram account to pair. It ignores every other message until then.`
    case 'Running':
      return `${botName.value} answers your private chat.`
    case 'AuthError':
      return isOwner
        ? 'Telegram rejected the saved bot token. Save a new token from BotFather, or remove the bot.'
        : 'Telegram rejected the deployment’s bot token. Ask the operator to check TelegramBot__Token.'
    case 'Blocked':
      if (view.management === 'Unavailable') return ''
      return isOwner
        ? 'The saved bot token can’t be read, or the server’s Bot API address is invalid. The bot stays off until the operator fixes it or you remove the bot.'
        : 'The deployment’s Telegram settings are incomplete or invalid. Ask the operator to set both TelegramBot__Token and TelegramBot__OwnerUserId.'
    default:
      return ''
  }
})

/** Validated `t.me` deep link `href`, or `null` so only the copyable command is offered. */
const deepLinkHref = computed(() => {
  const link = activeChallenge.value?.deepLink ?? null
  const href = toExternalHref(link)
  return href !== null && new URL(href).hostname === 't.me' ? href : null
})

const secondsLeft = computed(() => {
  if (activeChallenge.value === null) return 0
  const remainingMs = Date.parse(activeChallenge.value.expiresAt) - nowMs.value
  return Number.isNaN(remainingMs) ? 0 : Math.max(0, Math.ceil(remainingMs / 1_000))
})

/** Remaining challenge time formatted as `m:ss`. */
const countdownText = computed(() => {
  const minutes = Math.floor(secondsLeft.value / 60)
  const seconds = String(secondsLeft.value % 60).padStart(2, '0')
  return `${minutes}:${seconds}`
})

const isWaitingForPairing = computed(() => activeChallenge.value !== null && secondsLeft.value > 0)

const saveTokenButtonLabel = computed(() => {
  if (busyAction.value === 'save') return 'Checking with Telegram…'
  return settings.value?.hasBotToken ? 'Save New Token' : 'Save Bot Token'
})

const visibility = useDocumentVisibility()
const { pause: stopClock, resume: startClock } = useIntervalFn(
  () => {
    nowMs.value = Date.now()
  },
  countdownTickMs,
  { immediate: false },
)
const { pause: stopPairingPoll, resume: startPairingPoll } = useTimeoutPoll(
  pollPairingStatus,
  pairingPollIntervalMs,
  { immediate: false },
)

watch(visibility, (state) => {
  if (state === 'visible' && activeChallenge.value !== null) nowMs.value = Date.now()
})
watch(isWaitingForPairing, (waiting) => (waiting ? startClock() : stopClock()))
// Pause status polling while the tab is hidden and resume when the owner returns.
watch(
  () => isWaitingForPairing.value && visibility.value === 'visible',
  (shouldPoll) => (shouldPoll ? startPairingPoll() : stopPairingPoll()),
)
watch(
  () => activeChallenge.value !== null && secondsLeft.value === 0,
  (expired) => {
    if (!expired) return
    activeChallenge.value = null
    pairingNotice.value = expiredPairingNotice
  },
)

/** Updates stored settings and closes transient UI states that no longer apply. */
function applySettings(view: TelegramBotSettingsView) {
  settings.value = view
  if (view.management !== 'Owner' || !view.hasBotToken || view.isPaired) {
    activeChallenge.value = null
  }
  if (!view.canStoreBotToken || !view.hasBotToken) isRotatingToken.value = false
}

/** Fetches the current bot settings and live polling status. */
async function loadSettings() {
  loadState.value = 'loading'
  try {
    const response = await readTelegramSettings()
    if (response.status === 200 && response.body !== null) {
      applySettings(response.body)
      loadState.value = 'ready'
      return
    }
    const message = await describeOwnerFailure(response, () => emit('sessionEnded'))
    if (message === null) return
    loadError.value = message
  } catch {
    loadError.value = unreachableMessage
  }
  loadState.value = 'error'
}

/** Announces an action outcome and optionally moves focus to it when its trigger control unmounts. */
async function announceOutcome(message: string, options: { focus?: boolean } = {}) {
  outcome.value = message
  if (!options.focus) return
  await nextTick()
  outcomeElement.value?.focus()
}

/** Maps a failed mutation response to an owner-facing message, or `null` when signing out. */
async function describeActionFailure(response: OwnerApiResponse): Promise<string | null> {
  if (response.status === 400 || response.status === 409) {
    return readProblemDetail(response) ?? 'Violet didn’t accept this change.'
  }
  if (response.status === 503) {
    return readProblemDetail(response) ?? describeAuthFailure(response)
  }
  return describeOwnerFailure(response, () => emit('sessionEnded'))
}

/**
 * Runs a settings mutation and applies the returned settings view. On failure, passes an error
 * message to `onError` unless the browser session ended and navigation to sign-in started.
 */
async function runAction<T extends TelegramBotSettingsView | TelegramPairingChallenge>(
  action: TelegramBotAction,
  request: () => Promise<OwnerApiResponse<T>>,
  onError: (message: string) => void,
): Promise<T | null> {
  if (busyAction.value !== null) return null
  busyAction.value = action
  actionError.value = ''
  outcome.value = ''
  try {
    const response = await request()
    if (response.status === 200 && response.body !== null) {
      applySettings('settings' in response.body ? response.body.settings : response.body)
      return response.body
    }
    const message = await describeActionFailure(response)
    if (message !== null) onError(message)
  } catch {
    onError(unreachableMessage)
  } finally {
    busyAction.value = null
  }
  return null
}

/** Returns a validation error for a trimmed bot token input, or an empty string when valid. */
function validateBotToken(trimmedToken: string): string {
  if (trimmedToken === '') return 'Paste the bot token BotFather sent you.'
  if (!botTokenPattern.test(trimmedToken)) {
    return 'That doesn’t look like a bot token. It has digits, a colon, then letters, digits, - or _, with no spaces.'
  }
  return ''
}

/** Summarizes what changed after saving a new or rotated bot token. */
function formatTokenSavedMessage(wasPaired: boolean, isPairedNow: boolean): string {
  if (wasPaired && !isPairedNow) {
    return `Token saved for ${botName.value}. It belongs to a different bot, so the paired account was cleared.`
  }
  if (isPairedNow) {
    return `New token saved for ${botName.value}. The paired account stays connected.`
  }
  return `Token saved for ${botName.value}. Next, pair your Telegram account.`
}

/** Validates the pasted token locally, then sends it to the server for Telegram verification. */
async function saveToken() {
  const trimmedToken = tokenInput.value.trim()
  tokenError.value = validateBotToken(trimmedToken)
  if (tokenError.value !== '') {
    await nextTick()
    document.getElementById(tokenId)?.focus()
    return
  }
  const wasPaired = settings.value?.isPaired ?? false
  const saved = await runAction(
    'save',
    () => saveTelegramBotToken(trimmedToken),
    (message) => {
      tokenError.value = message
    },
  )
  if (saved === null) return
  tokenInput.value = ''
  isRotatingToken.value = false
  await announceOutcome(formatTokenSavedMessage(wasPaired, saved.isPaired), { focus: true })
}

/** Shows or hides the token rotation form and keeps focus on an active control. */
async function toggleTokenRotation(options: { returnFocus?: boolean } = {}) {
  isRotatingToken.value = !isRotatingToken.value
  tokenInput.value = ''
  tokenError.value = ''
  await nextTick()
  if (isRotatingToken.value) document.getElementById(tokenId)?.focus()
  else if (options.returnFocus) unrefElement(rotateButton)?.focus()
}

/** Requests a fresh one-time pairing challenge and reveals its deep link and `/start` command. */
async function startPairing() {
  pairingNotice.value = ''
  const started = await runAction('pair', startTelegramPairing, (message) => {
    actionError.value = message
  })
  if (started === null) return
  nowMs.value = Date.now()
  activeChallenge.value = started
}

/** Cancels the active pairing challenge on the server. */
async function cancelPairing() {
  const cancelled = await runAction('cancel', cancelTelegramPairing, (message) => {
    actionError.value = message
  })
  if (cancelled === null) return
  activeChallenge.value = null
  await announceOutcome('Pairing cancelled. The code no longer works.', { focus: true })
}

/** Checks whether the owner completed pairing in Telegram while the challenge card is open. */
async function pollPairingStatus() {
  const challengeAtStart = activeChallenge.value
  if (challengeAtStart === null) return
  try {
    const response = await readTelegramSettings()
    // Ignore stale responses if the owner cancelled or restarted pairing while in flight.
    if (activeChallenge.value !== challengeAtStart) return
    if (response.status === 200 && response.body !== null) {
      const view = response.body
      // Capture focus before `applySettings` unmounts the pairing card.
      const hadFocus = pairingCard.value?.contains(document.activeElement) ?? false
      applySettings(view)
      if (view.isPaired) {
        await announceOutcome(
          `Paired with ${view.ownerDisplayName ?? 'your Telegram account'}. ${botName.value} now answers your private chat.`,
          { focus: hadFocus },
        )
      } else if (view.pairingExpiresAt === null) {
        const didExpire = Date.now() >= Date.parse(challengeAtStart.expiresAt)
        activeChallenge.value = null
        pairingNotice.value = didExpire
          ? expiredPairingNotice
          : 'The pairing code is no longer valid. Start pairing again.'
      }
      return
    }
    if (response.status === 401) {
      const message = await describeOwnerFailure(response, () => emit('sessionEnded'))
      if (message === null) activeChallenge.value = null
    }
  } catch {
    // Transient network errors retry on the next poll tick.
  }
}

/** Opens the confirmation dialog for unpairing the account or removing the bot. */
function requestConfirmation(action: ConfirmableBotAction) {
  pendingConfirmation.value =
    action === 'unpair'
      ? {
          action,
          title: `Unpair ${settings.value?.ownerDisplayName ?? 'this Telegram account'}?`,
          description: `${botName.value} stops answering this account right away. Pair again to use it.`,
          confirmLabel: 'Unpair Account',
          busyLabel: 'Unpairing…',
          cancelLabel: 'Stay Paired',
        }
      : {
          action,
          title: `Remove ${botName.value}?`,
          description:
            'Violet forgets the bot token and the paired account, and the bot stops answering. Items already saved stay in Vault.',
          confirmLabel: 'Remove Bot',
          busyLabel: 'Removing…',
          cancelLabel: 'Keep Bot',
        }
  confirmError.value = ''
  outcome.value = ''
  isConfirmOpen.value = true
}

/** Executes the confirmed destructive action and announces the result. */
async function confirmPendingAction() {
  const pending = pendingConfirmation.value
  if (pending === null || busyAction.value !== null) return
  confirmError.value = ''
  let didFail = false
  const updatedSettings = await runAction(
    pending.action,
    pending.action === 'unpair' ? unpairTelegramOwner : removeTelegramBot,
    (message) => {
      didFail = true
      confirmError.value = message
    },
  )
  if (updatedSettings === null) {
    // When `didFail` is false, the session ended and the router is navigating to sign-in.
    if (!didFail) isConfirmOpen.value = false
    return
  }
  tokenInput.value = ''
  outcome.value =
    pending.action === 'unpair'
      ? 'The Telegram account was unpaired. Pair again to use the bot.'
      : 'The bot was removed. It no longer answers in Telegram.'
  isConfirmOpen.value = false
}

/**
 * Redirects dialog close focus to the status announcement because the button that opened the
 * dialog was removed by the confirmed change.
 */
function onDialogCloseFocus(event: Event) {
  if (outcome.value === '') return
  event.preventDefault()
  outcomeElement.value?.focus()
}

onMounted(loadSettings)
// Clear sensitive in-memory values when leaving the screen.
onBeforeUnmount(() => {
  tokenInput.value = ''
  activeChallenge.value = null
})
</script>

<template>
  <section :aria-labelledby="headingId" class="flex flex-col gap-4">
    <div class="flex flex-col gap-1">
      <h2 :id="headingId" class="text-lg font-semibold">Telegram bot</h2>
      <p class="text-sm text-pretty text-muted-foreground">
        Save links and images to Vault and search them from a private chat with your own bot.
      </p>
    </div>

    <div v-if="loadState === 'loading'" class="flex flex-col gap-3">
      <p role="status" class="sr-only">Loading Telegram bot settings…</p>
      <Skeleton class="h-5 w-48 motion-reduce:animate-none" aria-hidden="true" />
      <Skeleton class="h-32 w-full motion-reduce:animate-none" aria-hidden="true" />
    </div>

    <Alert v-else-if="loadState === 'error'" variant="destructive">
      <AlertDescription class="flex flex-col items-start gap-2">
        <span>{{ loadError }}</span>
        <Button type="button" variant="outline" size="sm" @click="loadSettings">Try Again</Button>
      </AlertDescription>
    </Alert>

    <template v-else-if="settings">
      <div class="flex flex-col gap-1">
        <p class="flex flex-wrap items-center gap-2 text-sm">
          <span class="font-medium">Status:</span>
          <Badge
            :variant="
              settings.status === 'Blocked' || settings.status === 'AuthError'
                ? 'destructive'
                : 'secondary'
            "
          >
            {{ statusLabels[settings.status] }}
          </Badge>
        </p>
        <p v-if="statusDetail" class="text-sm text-pretty text-muted-foreground">
          {{ statusDetail }}
        </p>
      </div>

      <p
        ref="outcomeElement"
        role="status"
        tabindex="-1"
        class="text-sm outline-none empty:hidden focus-visible:rounded-sm focus-visible:ring-2 focus-visible:ring-ring"
      >
        {{ outcome }}
      </p>

      <Alert v-if="settings.management === 'Unavailable'" variant="destructive">
        <CircleAlert aria-hidden="true" />
        <AlertTitle>The Telegram bot is off on this server</AlertTitle>
        <AlertDescription>
          The server has both deployment bot settings (<code>TelegramBot__Token</code> or
          <code>TelegramBot__OwnerUserId</code>) and owner key storage
          (<code>TelegramBot__OwnerSettings__KeyDirectory</code>). Ask the operator to keep only one
          of them.
        </AlertDescription>
      </Alert>

      <template v-else-if="settings.management === 'Deployment'">
        <p class="text-sm text-pretty">
          The server’s deployment configuration manages this bot, so it can’t be changed here. To
          set it up in Settings instead, the operator removes <code>TelegramBot__Token</code> and
          <code>TelegramBot__OwnerUserId</code> and sets
          <code>TelegramBot__OwnerSettings__KeyDirectory</code>.
        </p>
        <dl
          v-if="settings.botUsername"
          class="grid gap-x-4 gap-y-2 rounded-xl border p-4 text-sm sm:grid-cols-[auto_1fr]"
        >
          <dt class="font-medium">Bot</dt>
          <dd class="min-w-0 break-words text-muted-foreground">@{{ settings.botUsername }}</dd>
        </dl>
      </template>

      <template v-else>
        <Alert v-if="!settings.canStoreBotToken">
          <CircleAlert aria-hidden="true" />
          <AlertTitle>Bot token storage is off on this server</AlertTitle>
          <AlertDescription>
            Ask the operator to mount a persistent key directory and set
            <code>TelegramBot__OwnerSettings__KeyDirectory</code> to its path. If that is already
            set, check that <code>TelegramBot__ApiBaseUrl</code> is empty or a plain HTTP(S) origin.
          </AlertDescription>
        </Alert>

        <div v-if="!settings.hasBotToken" class="flex flex-col gap-3">
          <h3 class="font-medium">Create a bot with BotFather</h3>
          <ol class="flex list-decimal flex-col gap-1.5 ps-5 text-sm text-pretty">
            <li>
              In Telegram, open
              <a
                href="https://t.me/BotFather"
                target="_blank"
                rel="noopener noreferrer"
                referrerpolicy="no-referrer"
                class="font-medium underline underline-offset-4 hover:text-primary"
                >@BotFather</a
              >
              and send <code>/newbot</code>. Pick a name and a username ending in “bot”.
            </li>
            <li>
              Send <code>/setjoingroups</code>, choose your bot, then <strong>Disable</strong> so
              nobody can add it to a group.
            </li>
            <li>
              Keep inline mode off. New bots start with it off; if you turned it on, send
              <code>/mybots</code>, choose your bot, then Bot Settings → Inline Mode → Turn off.
            </li>
            <li>Copy the token BotFather sends and paste it below.</li>
          </ol>
        </div>

        <dl
          v-if="settings.hasBotToken"
          class="grid gap-x-4 gap-y-2 rounded-xl border p-4 text-sm sm:grid-cols-[auto_1fr]"
        >
          <dt class="font-medium">Bot</dt>
          <dd class="min-w-0 break-words text-muted-foreground">
            {{ settings.botUsername ? `@${settings.botUsername}` : 'Username not available' }}
          </dd>
          <template v-if="settings.isPaired">
            <dt class="font-medium">Paired account</dt>
            <dd class="min-w-0 break-words text-muted-foreground">
              {{ settings.ownerDisplayName ?? 'Telegram account' }}
              <template v-if="settings.ownerPairedAt">
                · Paired {{ formatLibraryDate(settings.ownerPairedAt) }}
              </template>
            </dd>
          </template>
        </dl>

        <div
          v-if="settings.hasBotToken && !settings.isPaired && settings.canStoreBotToken"
          ref="pairingCard"
          class="flex flex-col gap-3 rounded-xl border p-4"
        >
          <h3 class="font-medium">Pair your Telegram account</h3>
          <p class="text-sm text-pretty text-muted-foreground">
            Pairing tells {{ botName }} which Telegram account is yours. The code works once, for
            five minutes.
          </p>
          <AnimatePresence mode="wait" :initial="false">
            <motion.div
              v-if="activeChallenge"
              key="challenge"
              v-bind="stepMotion"
              :transition="stepTransition"
              class="flex flex-col gap-3"
            >
              <p class="text-sm text-pretty">
                Open the chat on the device where you use Telegram and tap <strong>Start</strong>.
                Violet picks it up here on its own.
              </p>
              <Button v-if="deepLinkHref" as-child class="h-10 self-start">
                <a
                  v-focus-on-mount
                  :href="deepLinkHref"
                  target="_blank"
                  rel="noopener noreferrer"
                  referrerpolicy="no-referrer"
                >
                  <ExternalLink aria-hidden="true" />
                  Open {{ botName }} in Telegram
                </a>
              </Button>
              <CopyableValue label="Pairing command" :value="`/start ${activeChallenge.code}`" />
              <p class="text-sm text-muted-foreground">
                Or send this command to {{ botName }} yourself. The code expires in
                <time
                  :datetime="`PT${secondsLeft}S`"
                  class="font-medium text-foreground tabular-nums"
                  >{{ countdownText }}</time
                >.
              </p>
              <Button
                type="button"
                variant="outline"
                class="h-10 self-start"
                :disabled="busyAction !== null"
                @click="cancelPairing"
              >
                {{ busyAction === 'cancel' ? 'Cancelling…' : 'Cancel' }}
              </Button>
            </motion.div>
            <motion.div
              v-else
              key="start"
              v-bind="stepMotion"
              :transition="stepTransition"
              class="flex flex-col items-start gap-2"
            >
              <p v-if="pairingNotice" class="text-sm text-pretty">{{ pairingNotice }}</p>
              <p
                v-else-if="settings.pairingExpiresAt"
                class="text-sm text-pretty text-muted-foreground"
              >
                A code from earlier is still open. Start pairing again to get a new code here.
              </p>
              <Button
                type="button"
                class="h-10"
                :disabled="busyAction !== null"
                @click="startPairing"
              >
                {{ busyAction === 'pair' ? 'Starting…' : 'Start Pairing' }}
              </Button>
            </motion.div>
          </AnimatePresence>
        </div>

        <p v-if="actionError" role="alert" class="text-sm text-destructive">{{ actionError }}</p>

        <div v-if="settings.hasBotToken" class="flex flex-wrap items-center gap-3">
          <Button
            v-if="settings.canStoreBotToken"
            ref="rotateButton"
            type="button"
            variant="outline"
            class="h-10"
            :aria-controls="isRotatingToken ? tokenFormId : undefined"
            :aria-expanded="isRotatingToken"
            :disabled="busyAction !== null"
            @click="toggleTokenRotation()"
          >
            Rotate Token
          </Button>
          <Button
            v-if="settings.isPaired"
            type="button"
            variant="outline"
            class="h-10"
            :disabled="busyAction !== null"
            @click="requestConfirmation('unpair')"
          >
            Unpair Account
          </Button>
          <Button
            type="button"
            variant="destructive"
            class="h-10"
            :disabled="busyAction !== null"
            @click="requestConfirmation('remove')"
          >
            Remove Bot
          </Button>
        </div>

        <AnimatePresence :initial="false">
          <motion.form
            v-if="settings.canStoreBotToken && (!settings.hasBotToken || isRotatingToken)"
            :id="tokenFormId"
            key="token"
            v-bind="stepMotion"
            :transition="stepTransition"
            method="post"
            novalidate
            :aria-labelledby="headingId"
            class="flex flex-col gap-3"
            @submit.prevent="saveToken"
          >
            <div class="flex flex-col gap-2">
              <FieldLabel :for="tokenId">
                {{ settings.hasBotToken ? 'New bot token' : 'Bot token' }}
              </FieldLabel>
              <FieldDescription :id="tokenHintId">
                <template v-if="settings.hasBotToken">
                  A token for the same bot keeps the paired account. A token for a different bot
                  unpairs it.
                </template>
                <template v-else>
                  Violet checks it with Telegram, stores it encrypted, and never shows it again.
                </template>
              </FieldDescription>
              <PasswordInput
                :id="tokenId"
                v-model="tokenInput"
                value-name="bot token"
                name="telegram-bot-token"
                autocomplete="off"
                autocapitalize="none"
                autocorrect="off"
                spellcheck="false"
                required
                :aria-invalid="tokenError ? true : undefined"
                :aria-describedby="tokenError ? `${tokenHintId} ${tokenErrorId}` : tokenHintId"
              />
              <p v-if="tokenError" :id="tokenErrorId" class="text-sm text-destructive">
                {{ tokenError }}
              </p>
            </div>
            <div class="flex flex-wrap items-center gap-3">
              <Button type="submit" class="h-10" :disabled="busyAction !== null">
                {{ saveTokenButtonLabel }}
              </Button>
              <Button
                v-if="settings.hasBotToken"
                type="button"
                variant="ghost"
                class="h-10"
                :disabled="busyAction !== null"
                @click="toggleTokenRotation({ returnFocus: true })"
              >
                Keep Current Token
              </Button>
            </div>
          </motion.form>
        </AnimatePresence>
      </template>

      <TelegramBotUsageGuide
        v-if="settings.management !== 'Unavailable'"
        :signed-links-enabled="settings.signedLinksEnabled"
      />
    </template>

    <AlertDialog v-model:open="isConfirmOpen">
      <AlertDialogContent @close-auto-focus="onDialogCloseFocus">
        <AlertDialogHeader>
          <AlertDialogTitle>{{ pendingConfirmation?.title }}</AlertDialogTitle>
          <AlertDialogDescription>{{ pendingConfirmation?.description }}</AlertDialogDescription>
        </AlertDialogHeader>
        <p v-if="confirmError" role="alert" class="text-sm text-destructive">{{ confirmError }}</p>
        <AlertDialogFooter>
          <AlertDialogCancel :disabled="busyAction !== null">{{
            pendingConfirmation?.cancelLabel
          }}</AlertDialogCancel>
          <Button
            type="button"
            variant="destructive"
            :disabled="busyAction !== null"
            @click="confirmPendingAction"
          >
            {{
              busyAction === pendingConfirmation?.action
                ? pendingConfirmation.busyLabel
                : pendingConfirmation?.confirmLabel
            }}
          </Button>
        </AlertDialogFooter>
      </AlertDialogContent>
    </AlertDialog>
  </section>
</template>
