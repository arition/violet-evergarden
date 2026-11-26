<script setup lang="ts">
import { nextTick, onMounted, shallowRef, useId, useTemplateRef } from 'vue'
import { Alert, AlertDescription } from '@/components/ui/alert'
import { Button } from '@/components/ui/button'
import { Field, FieldDescription, FieldLabel } from '@/components/ui/field'
import { Input } from '@/components/ui/input'
import { Skeleton } from '@/components/ui/skeleton'
import { Switch } from '@/components/ui/switch'
import { unreachableMessage } from '@/lib/authApi'
import { readProblemDetail } from '@/lib/ownerApi'
import { describeOwnerFailure } from '@/lib/ownerSession'
import {
  maxStreamTtlDays,
  minStreamTtlDays,
  readCaptureSettings,
  saveCaptureSettings,
} from '@/lib/settingsApi'
import type { CaptureSettings } from '@/lib/settingsApi'

const emit = defineEmits<{
  /** The browser session ended; the parent should send the owner to sign in. */
  sessionEnded: []
}>()

const headingId = useId()
const ttlId = useId()
const ttlHintId = useId()
const ttlErrorId = useId()
const visualId = useId()
const visualHintId = useId()

const status = shallowRef<'loading' | 'ready' | 'error'>('loading')
const loadError = shallowRef('')
/** The retention as typed, so an unfinished value is not replaced while editing. */
const streamTtlDays = shallowRef<string | number>('')
const visualSnapshotsEnabled = shallowRef(false)
const ttlError = shallowRef('')
const saveError = shallowRef('')
const savedMessage = shallowRef('')
const isSaving = shallowRef(false)
const ttlInput = useTemplateRef<InstanceType<typeof Input>>('ttlInput')

/** Shows the stored values, replacing anything typed. */
function apply(settings: CaptureSettings) {
  streamTtlDays.value = String(settings.streamTtlDays)
  visualSnapshotsEnabled.value = settings.visualSnapshotsEnabled
}

/** Reads the stored settings. */
async function load() {
  status.value = 'loading'
  try {
    const response = await readCaptureSettings()
    if (response.status === 200 && response.body !== null) {
      apply(response.body)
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

/** Reads the typed retention, or returns `null` and explains what is wrong with it. */
function readTtlDays(): number | null {
  const value = streamTtlDays.value.toString().trim()
  const days = Number(value)
  if (!/^\d+$/.test(value) || days < minStreamTtlDays || days > maxStreamTtlDays) {
    ttlError.value = `Enter a whole number of days from ${minStreamTtlDays} to ${maxStreamTtlDays.toLocaleString()}.`
    return null
  }
  return days
}

/** Saves both settings and shows the values the server stored. */
async function save() {
  if (isSaving.value) return
  savedMessage.value = ''
  saveError.value = ''
  const days = readTtlDays()
  if (days === null) {
    await nextTick()
    ttlInput.value?.$el.focus()
    return
  }
  isSaving.value = true
  try {
    const response = await saveCaptureSettings({
      streamTtlDays: days,
      visualSnapshotsEnabled: visualSnapshotsEnabled.value,
    })
    if (response.status === 200 && response.body !== null) {
      apply(response.body)
      savedMessage.value = 'Capture settings saved.'
      return
    }
    const message =
      response.status === 400
        ? (readProblemDetail(response) ?? 'Violet didn’t accept these settings.')
        : await describeOwnerFailure(response, () => emit('sessionEnded'))
    if (message !== null) saveError.value = message
  } catch {
    saveError.value = unreachableMessage
  } finally {
    isSaving.value = false
  }
}

onMounted(load)
</script>

<template>
  <section :aria-labelledby="headingId" class="flex flex-col gap-4">
    <div class="flex flex-col gap-1">
      <h2 :id="headingId" class="text-lg font-semibold">Capture</h2>
      <p class="text-sm text-pretty text-muted-foreground">
        How long passive Stream captures stay, and what a Vault page save keeps.
      </p>
    </div>

    <div v-if="status === 'loading'" class="flex flex-col gap-3">
      <p role="status" class="sr-only">Loading capture settings…</p>
      <Skeleton class="h-8 w-40 motion-reduce:animate-none" aria-hidden="true" />
      <Skeleton class="h-5 w-72 motion-reduce:animate-none" aria-hidden="true" />
    </div>

    <Alert v-else-if="status === 'error'" variant="destructive">
      <AlertDescription class="flex flex-col items-start gap-2">
        <span>{{ loadError }}</span>
        <Button type="button" variant="outline" size="sm" @click="load">Try Again</Button>
      </AlertDescription>
    </Alert>

    <form
      v-else
      method="post"
      novalidate
      :aria-labelledby="headingId"
      class="flex flex-col gap-6"
      @submit.prevent="save"
    >
      <Field>
        <FieldLabel :for="ttlId">Keep Stream captures for (days)</FieldLabel>
        <FieldDescription :id="ttlHintId">
          From {{ minStreamTtlDays }} to {{ maxStreamTtlDays.toLocaleString() }} days after an item
          was last captured. A change applies to captures from now on; items already in Stream keep
          their current expiry. Favorites and Vault items are never removed.
        </FieldDescription>
        <div>
          <Input
            :id="ttlId"
            ref="ttlInput"
            v-model="streamTtlDays"
            name="stream-ttl-days"
            type="number"
            inputmode="numeric"
            :min="minStreamTtlDays"
            :max="maxStreamTtlDays"
            step="1"
            required
            autocomplete="off"
            :aria-invalid="ttlError ? true : undefined"
            :aria-describedby="ttlError ? `${ttlHintId} ${ttlErrorId}` : ttlHintId"
            class="h-10 w-32"
            @input="ttlError = ''"
          />
        </div>
        <p v-if="ttlError" :id="ttlErrorId" class="text-sm text-destructive">{{ ttlError }}</p>
      </Field>

      <div class="flex items-start gap-3">
        <Switch
          :id="visualId"
          v-model="visualSnapshotsEnabled"
          name="visual-snapshots"
          :aria-describedby="visualHintId"
          class="mt-0.5"
        />
        <div class="flex flex-col gap-1">
          <FieldLabel :for="visualId">Save a full-page screenshot with Vault pages</FieldLabel>
          <FieldDescription :id="visualHintId">
            Every Vault page save then needs a screenshot as well as the archived HTML. The browser
            extension takes one; saving an address from Violet needs the server’s renderer.
          </FieldDescription>
        </div>
      </div>

      <Alert v-if="saveError" variant="destructive">
        <AlertDescription>{{ saveError }}</AlertDescription>
      </Alert>
      <div class="flex flex-wrap items-center gap-3">
        <Button type="submit" class="h-10" :disabled="isSaving">
          {{ isSaving ? 'Saving…' : 'Save Capture Settings' }}
        </Button>
        <p role="status" class="text-sm text-muted-foreground">{{ savedMessage }}</p>
      </div>
    </form>
  </section>
</template>
