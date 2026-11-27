<script setup lang="ts">
import { MonitorSmartphone } from '@lucide/vue'
import { AnimatePresence, motion } from 'motion-v'
import { computed, onMounted, shallowRef, useId, useTemplateRef } from 'vue'
import { RouterLink } from 'vue-router'
import {
  AlertDialog,
  AlertDialogCancel,
  AlertDialogContent,
  AlertDialogDescription,
  AlertDialogFooter,
  AlertDialogHeader,
  AlertDialogTitle,
} from '@/components/ui/alert-dialog'
import { Alert, AlertDescription } from '@/components/ui/alert'
import { Badge } from '@/components/ui/badge'
import { Button } from '@/components/ui/button'
import { Skeleton } from '@/components/ui/skeleton'
import { unreachableMessage } from '@/lib/authApi'
import { formatLibraryDate } from '@/lib/libraryItemText'
import { arrivalChipMotion } from '@/lib/motion'
import { describeOwnerFailure } from '@/lib/ownerSession'
import { pairingPath } from '@/lib/pairingLink'
import { listPairedDevices, revokePairedDevice } from '@/lib/settingsApi'
import type { PairedDevice } from '@/lib/settingsApi'

const emit = defineEmits<{
  /** The browser session ended; the parent should send the owner to sign in. */
  sessionEnded: []
}>()

const headingId = useId()
const status = shallowRef<'loading' | 'ready' | 'error'>('loading')
const loadError = shallowRef('')
const devices = shallowRef<PairedDevice[]>([])
/** The device the confirmation dialog is about, kept while the dialog closes. */
const pendingDevice = shallowRef<PairedDevice | null>(null)
const isConfirmOpen = shallowRef(false)
const isRevoking = shallowRef(false)
const revokeError = shallowRef('')
const outcome = shallowRef('')
const outcomeElement = useTemplateRef<HTMLParagraphElement>('outcomeElement')

const activeCount = computed(
  () => devices.value.filter((device) => device.revokedAt === null).length,
)

/** Reads the device list. A quiet reload keeps the current list on screen while it runs. */
async function load(options: { quiet?: boolean } = {}) {
  if (!options.quiet) status.value = 'loading'
  try {
    const response = await listPairedDevices()
    if (response.status === 200 && Array.isArray(response.body)) {
      devices.value = response.body
      status.value = 'ready'
      return
    }
    const message = await describeOwnerFailure(response, () => emit('sessionEnded'))
    if (message === null) return
    loadError.value = message
  } catch {
    loadError.value = unreachableMessage
  }
  status.value = 'error'
}

/** Opens the confirmation for one device. */
function askToRevoke(device: PairedDevice) {
  pendingDevice.value = device
  revokeError.value = ''
  outcome.value = ''
  isConfirmOpen.value = true
}

/** Revokes the device in the dialog, then rereads the list from the server. */
async function revoke() {
  const device = pendingDevice.value
  if (device === null || isRevoking.value) return
  isRevoking.value = true
  revokeError.value = ''
  try {
    const response = await revokePairedDevice(device.id)
    if (response.status === 204 || response.status === 404) {
      outcome.value =
        response.status === 204
          ? `${device.name} was revoked. It can no longer save captures.`
          : `${device.name} was already revoked.`
      isConfirmOpen.value = false
      await load({ quiet: true })
      return
    }
    const message = await describeOwnerFailure(response, () => emit('sessionEnded'))
    if (message === null) {
      isConfirmOpen.value = false
      return
    }
    revokeError.value = message
  } catch {
    revokeError.value = unreachableMessage
  } finally {
    isRevoking.value = false
  }
}

/**
 * The Revoke button that opened the dialog is gone after a revocation, so focus moves to the
 * result instead of falling back to the page.
 */
function onDialogCloseFocus(event: Event) {
  if (outcome.value === '') return
  event.preventDefault()
  outcomeElement.value?.focus()
}

onMounted(() => load())
</script>

<template>
  <section :aria-labelledby="headingId" class="flex flex-col gap-4">
    <div class="flex flex-col gap-1">
      <h2 :id="headingId" class="text-lg font-semibold">Paired devices</h2>
      <p class="text-sm text-pretty text-muted-foreground">
        Each browser extension saves captures with its own token. Revoking one stops it at its next
        request and leaves your other devices and this browser signed in.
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

    <div v-if="status === 'loading'" class="flex flex-col gap-2">
      <p role="status" class="sr-only">Loading paired devices…</p>
      <Skeleton class="h-14 w-full motion-reduce:animate-none" aria-hidden="true" />
      <Skeleton class="h-14 w-full motion-reduce:animate-none" aria-hidden="true" />
    </div>

    <Alert v-else-if="status === 'error'" variant="destructive">
      <AlertDescription class="flex flex-col items-start gap-2">
        <span>{{ loadError }}</span>
        <Button type="button" variant="outline" size="sm" @click="load()">Try Again</Button>
      </AlertDescription>
    </Alert>

    <p v-else-if="devices.length === 0" class="text-sm text-muted-foreground">
      No browser extension is paired yet.
    </p>

    <template v-else>
      <p class="text-sm text-muted-foreground">
        {{ activeCount }} of {{ devices.length }}
        {{ devices.length === 1 ? 'device is' : 'devices are' }} active.
      </p>
      <ul :aria-labelledby="headingId" class="flex flex-col divide-y rounded-xl border">
        <li
          v-for="device in devices"
          :key="device.id"
          class="flex flex-wrap items-center gap-3 px-4 py-3"
        >
          <MonitorSmartphone aria-hidden="true" class="size-5 shrink-0 text-muted-foreground" />
          <div class="flex min-w-0 flex-1 flex-col gap-0.5">
            <p class="font-medium break-words">{{ device.name }}</p>
            <p class="text-sm text-muted-foreground">
              Paired {{ formatLibraryDate(device.createdAt) }}
              <template v-if="device.revokedAt">
                · Revoked {{ formatLibraryDate(device.revokedAt) }}
              </template>
            </p>
          </div>
          <AnimatePresence mode="wait" :initial="false">
            <motion.div
              v-if="device.revokedAt === null"
              key="active"
              v-bind="arrivalChipMotion"
              class="flex items-center gap-3"
            >
              <Badge variant="secondary">Active</Badge>
              <Button type="button" variant="outline" size="sm" @click="askToRevoke(device)">
                Revoke <span class="sr-only">{{ device.name }}</span>
              </Button>
            </motion.div>
            <motion.div v-else key="revoked" v-bind="arrivalChipMotion">
              <Badge variant="outline">Revoked</Badge>
            </motion.div>
          </AnimatePresence>
        </li>
      </ul>
    </template>

    <p class="text-sm text-pretty text-muted-foreground">
      To pair a new extension, start pairing in the extension, then approve its code on the
      <RouterLink
        :to="pairingPath"
        class="font-medium text-foreground underline underline-offset-4 hover:text-primary"
      >
        pairing page</RouterLink
      >.
    </p>

    <AlertDialog v-model:open="isConfirmOpen">
      <AlertDialogContent @close-auto-focus="onDialogCloseFocus">
        <AlertDialogHeader>
          <AlertDialogTitle>Revoke {{ pendingDevice?.name }}?</AlertDialogTitle>
          <AlertDialogDescription>
            This extension stops saving captures right away. To use it again, pair it again.
          </AlertDialogDescription>
        </AlertDialogHeader>
        <p v-if="revokeError" role="alert" class="text-sm text-destructive">{{ revokeError }}</p>
        <AlertDialogFooter>
          <AlertDialogCancel :disabled="isRevoking">Keep Device</AlertDialogCancel>
          <Button type="button" variant="destructive" :disabled="isRevoking" @click="revoke">
            {{ isRevoking ? 'Revoking…' : 'Revoke Device' }}
          </Button>
        </AlertDialogFooter>
      </AlertDialogContent>
    </AlertDialog>
  </section>
</template>
