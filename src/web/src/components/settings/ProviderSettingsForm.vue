<script setup lang="ts">
import { CircleAlert } from '@lucide/vue'
import {
  computed,
  nextTick,
  onBeforeUnmount,
  onMounted,
  reactive,
  shallowRef,
  useId,
  useTemplateRef,
  watch,
} from 'vue'
import ProviderFields from '@/components/settings/ProviderFields.vue'
import type { ProviderFieldErrors } from '@/components/settings/ProviderFields.vue'
import { Alert, AlertDescription, AlertTitle } from '@/components/ui/alert'
import { Badge } from '@/components/ui/badge'
import { Button } from '@/components/ui/button'
import { Skeleton } from '@/components/ui/skeleton'
import { describeAuthFailure, unreachableMessage } from '@/lib/authApi'
import { formatLibraryDate } from '@/lib/libraryItemText'
import { readProblemDetail } from '@/lib/ownerApi'
import type { OwnerApiResponse } from '@/lib/ownerApi'
import { describeOwnerFailure } from '@/lib/ownerSession'
import {
  checkProviderBaseUrl,
  maxEmbeddingDimensions,
  maxProviderApiKeyLength,
  maxProviderModelLength,
  readProviderSettings,
  requestEmbeddingRebuild,
  saveProviderSettings,
} from '@/lib/settingsApi'
import type {
  ApiKeyAction,
  ProviderInput,
  ProviderSettingsView,
  ProviderStatus,
  ProviderView,
} from '@/lib/settingsApi'

/** One provider as edited on this screen, before it is sent. */
interface ProviderDraft {
  enabled: boolean
  baseUrl: string
  model: string
  dimensions: string | number
  sendDimensions: boolean
  apiKeyAction: ApiKeyAction
  apiKey: string
}

const emit = defineEmits<{
  /** The browser session ended; the parent should send the owner to sign in. */
  sessionEnded: []
}>()

const printableAsciiWithoutSpaces = /^[\x21-\x7e]+$/

const statusLabels: Record<ProviderStatus, string> = {
  Off: 'Off',
  Active: 'Running',
  Inactive: 'Not running',
  Blocked: 'Blocked',
}

const headingId = useId()
const loadState = shallowRef<'loading' | 'ready' | 'error'>('loading')
const loadError = shallowRef('')
const settings = shallowRef<ProviderSettingsView | null>(null)
const vision = reactive<ProviderDraft>(emptyDraft())
const embeddings = reactive<ProviderDraft>(emptyDraft())
const visionErrors = shallowRef<ProviderFieldErrors>({})
const embeddingErrors = shallowRef<ProviderFieldErrors>({})
/** Whether search should send query text to the embedding provider once saved. */
const sendsSearchQueries = shallowRef(false)
const isSaving = shallowRef(false)
const saveError = shallowRef('')
const savedMessage = shallowRef('')
const isRebuilding = shallowRef(false)
const rebuildMessage = shallowRef('')
const rebuildError = shallowRef('')
const form = useTemplateRef<HTMLFormElement>('form')

const statusDetail = computed(() => {
  switch (settings.value?.status) {
    case 'Off':
      return 'No provider is set up. Keyword search and the local visual model still work.'
    case 'Inactive':
      return 'The server is running a different provider configuration. Check that every server instance uses the same settings.'
    case 'Blocked':
      return 'A saved API key can’t be read, usually because the server’s key storage changed or was lost. Nothing is sent to the providers until you enter the keys again and save.'
    default:
      return ''
  }
})

/** Deployment-managed providers, listed read-only. */
const deployedProviders = computed(() => [
  { label: 'Image descriptions', provider: settings.value?.vision ?? null },
  { label: 'Text embeddings', provider: settings.value?.embeddings ?? null },
])

/**
 * The read-only line about search words. In owner mode the embedding fields carry an editable
 * switch, so the line only shows while no embedding provider is saved.
 */
const shouldShowSearchSummary = computed(
  () => settings.value?.management !== 'Owner' || settings.value.embeddings === null,
)

const canRebuild = computed(
  () => settings.value?.embeddings != null && settings.value.management !== 'Unavailable',
)

/** A provider draft with nothing chosen. */
function emptyDraft(): ProviderDraft {
  return {
    enabled: false,
    baseUrl: '',
    model: '',
    dimensions: '',
    sendDimensions: false,
    apiKeyAction: 'clear',
    apiKey: '',
  }
}

/** Fills a draft from what the server holds, forgetting any typed key. */
function resetDraft(draft: ProviderDraft, stored: ProviderView | null) {
  Object.assign(draft, {
    enabled: stored !== null,
    baseUrl: stored?.baseUrl ?? '',
    model: stored?.model ?? '',
    dimensions: stored?.dimensions == null ? '' : String(stored.dimensions),
    sendDimensions: stored?.sendDimensions ?? false,
    apiKeyAction: stored?.hasApiKey ? 'keep' : 'clear',
    apiKey: '',
  } satisfies ProviderDraft)
}

/** Shows new server settings and resets both drafts to them. */
function applySettings(view: ProviderSettingsView) {
  settings.value = view
  resetDraft(vision, view.vision)
  resetDraft(embeddings, view.embeddings)
  sendsSearchQueries.value = view.sendsSearchQueries
  visionErrors.value = {}
  embeddingErrors.value = {}
}

// Turning text embeddings on when none are saved yet suggests semantic search for queries too.
// `applySettings` also flips `enabled`, but only for a saved provider, which this check skips.
watch(
  () => embeddings.enabled,
  (enabled, wasEnabled) => {
    if (enabled && !wasEnabled && settings.value?.embeddings === null) {
      sendsSearchQueries.value = true
    }
  },
)

/** Fetches the current provider settings and runtime status. */
async function loadSettings() {
  loadState.value = 'loading'
  try {
    const response = await readProviderSettings()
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

/** Validates one draft and builds its request payload, recording any field errors. */
function buildProviderInput(
  draft: ProviderDraft,
  kind: 'vision' | 'embeddings',
): { input: ProviderInput | null; errors: ProviderFieldErrors } {
  if (!draft.enabled) return { input: null, errors: {} }
  const errors: ProviderFieldErrors = {}
  const baseUrl = draft.baseUrl.trim()
  const baseUrlError = checkProviderBaseUrl(baseUrl)
  if (baseUrlError !== null) errors.baseUrl = baseUrlError
  const model = draft.model.trim()
  if (model === '' || model.length > maxProviderModelLength || /\p{Cc}/u.test(model)) {
    errors.model = 'Enter the model name the provider expects.'
  }
  const input: ProviderInput = { baseUrl, model, apiKeyAction: draft.apiKeyAction }
  if (kind === 'embeddings') {
    const value = draft.dimensions.toString().trim()
    const dimensions = Number(value)
    if (!/^\d+$/.test(value) || dimensions < 1 || dimensions > maxEmbeddingDimensions) {
      errors.dimensions = `Enter a whole number from 1 to ${maxEmbeddingDimensions.toLocaleString()}.`
    }
    input.dimensions = dimensions
    input.sendDimensions = draft.sendDimensions
  }
  if (draft.apiKeyAction === 'replace') {
    if (
      draft.apiKey.length === 0 ||
      draft.apiKey.length > maxProviderApiKeyLength ||
      !printableAsciiWithoutSpaces.test(draft.apiKey)
    ) {
      errors.apiKey = 'Paste the key: up to 1,024 characters, without spaces.'
    }
    input.apiKey = draft.apiKey
  }
  return { input, errors }
}

/** Checks whether a validated provider draft produced any field errors. */
function hasFieldErrors(errors: ProviderFieldErrors): boolean {
  return Object.keys(errors).length > 0
}

/** Maps a failed provider save response to an owner-facing message, or `null` when signing out. */
async function describeSaveFailure(response: OwnerApiResponse): Promise<string | null> {
  if (response.status === 400 || response.status === 409) {
    return readProblemDetail(response) ?? 'Violet didn’t accept these provider settings.'
  }
  if (response.status === 503) {
    return readProblemDetail(response) ?? describeAuthFailure(response)
  }
  return describeOwnerFailure(response, () => emit('sessionEnded'))
}

/** Saves both providers, or moves focus to the first field that needs fixing. */
async function save() {
  if (isSaving.value) return
  saveError.value = ''
  savedMessage.value = ''
  const visionResult = buildProviderInput(vision, 'vision')
  const embeddingResult = buildProviderInput(embeddings, 'embeddings')
  visionErrors.value = visionResult.errors
  embeddingErrors.value = embeddingResult.errors
  if (hasFieldErrors(visionResult.errors) || hasFieldErrors(embeddingResult.errors)) {
    await nextTick()
    form.value?.querySelector<HTMLElement>('[aria-invalid="true"]')?.focus()
    return
  }
  isSaving.value = true
  try {
    const response = await saveProviderSettings({
      vision: visionResult.input,
      embeddings: embeddingResult.input,
      sendsSearchQueries: embeddingResult.input !== null && sendsSearchQueries.value,
    })
    if (response.status === 200 && response.body !== null) {
      applySettings(response.body)
      savedMessage.value = 'AI provider settings saved.'
      return
    }
    const message = await describeSaveFailure(response)
    if (message !== null) saveError.value = message
  } catch {
    saveError.value = unreachableMessage
  } finally {
    isSaving.value = false
  }
}

/** Schedules re-embedding of stored text with the active embedding model. */
async function scheduleRebuild() {
  if (isRebuilding.value) return
  rebuildMessage.value = ''
  rebuildError.value = ''
  isRebuilding.value = true
  try {
    const response = await requestEmbeddingRebuild()
    if (response.status === 202) {
      rebuildMessage.value =
        'Re-indexing is scheduled. Search keeps working while Vault text is embedded again.'
      return
    }
    const message =
      response.status === 503
        ? 'Re-indexing needs a running embedding provider. Save the settings first, or check their status.'
        : await describeOwnerFailure(response, () => emit('sessionEnded'))
    if (message !== null) rebuildError.value = message
  } catch {
    rebuildError.value = unreachableMessage
  } finally {
    isRebuilding.value = false
  }
}

onMounted(loadSettings)
// Do not keep a typed key after leaving the screen.
onBeforeUnmount(() => {
  vision.apiKey = ''
  embeddings.apiKey = ''
})
</script>

<template>
  <section :aria-labelledby="headingId" class="flex flex-col gap-4">
    <div class="flex flex-col gap-1">
      <h2 :id="headingId" class="text-lg font-semibold">AI enrichment</h2>
      <p class="text-sm text-pretty text-muted-foreground">
        Optional OpenAI-compatible providers that describe Vault images and embed Vault text for
        semantic search. Stream captures are never sent.
      </p>
    </div>

    <div v-if="loadState === 'loading'" class="flex flex-col gap-3">
      <p role="status" class="sr-only">Loading AI provider settings…</p>
      <Skeleton class="h-5 w-48 motion-reduce:animate-none" aria-hidden="true" />
      <Skeleton class="h-40 w-full motion-reduce:animate-none" aria-hidden="true" />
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
          <Badge :variant="settings.status === 'Blocked' ? 'destructive' : 'secondary'">
            {{ statusLabels[settings.status] }}
          </Badge>
          <span v-if="settings.revision !== null" class="text-muted-foreground">
            Revision {{ settings.revision }}
          </span>
          <span v-if="settings.lastRebuildAt" class="text-muted-foreground">
            · Last re-index requested {{ formatLibraryDate(settings.lastRebuildAt) }}
          </span>
        </p>
        <p v-if="statusDetail" class="text-sm text-pretty text-muted-foreground">
          {{ statusDetail }}
        </p>
        <p v-if="shouldShowSearchSummary" class="text-sm text-pretty text-muted-foreground">
          {{
            settings.sendsSearchQueries
              ? 'Your search words are also sent to the embedding provider.'
              : 'Your search words are never sent to a provider.'
          }}
        </p>
      </div>

      <Alert v-if="settings.management === 'Unavailable'" variant="destructive">
        <CircleAlert aria-hidden="true" />
        <AlertTitle>AI enrichment is off on this server</AlertTitle>
        <AlertDescription>
          The server’s deployment provider settings are invalid. Ask the operator to fix or remove
          the <code>DeepEnrichment__Revision</code>, <code>DeepEnrichment__Vision__*</code> and
          <code>DeepEnrichment__Embeddings__*</code> variables, and check the API log.
        </AlertDescription>
      </Alert>

      <div v-else-if="settings.management === 'Deployment'" class="flex flex-col gap-3">
        <p class="text-sm text-pretty">
          Deployment environment variables manage these providers, so they can’t be changed here. To
          choose providers in Settings instead, the operator removes the
          <code>DeepEnrichment__Revision</code>, <code>DeepEnrichment__Vision__*</code> and
          <code>DeepEnrichment__Embeddings__*</code> variables.
        </p>
        <dl class="grid gap-x-4 gap-y-2 rounded-xl border p-4 text-sm sm:grid-cols-[auto_1fr]">
          <template v-for="{ label, provider } in deployedProviders" :key="label">
            <dt class="font-medium">{{ label }}</dt>
            <dd class="min-w-0 break-words text-muted-foreground">
              <template v-if="provider">
                {{ provider.model }} at {{ provider.baseUrl }}
                <template v-if="provider.dimensions !== null">
                  · {{ provider.dimensions }} dimensions
                </template>
                · {{ provider.hasApiKey ? 'API key set' : 'No API key' }}
              </template>
              <template v-else>Off</template>
            </dd>
          </template>
        </dl>
      </div>

      <form
        v-else
        ref="form"
        method="post"
        novalidate
        :aria-labelledby="headingId"
        class="flex flex-col gap-4"
        @submit.prevent="save"
      >
        <ProviderFields
          :key="`vision-${settings.revision}`"
          v-model:enabled="vision.enabled"
          v-model:base-url="vision.baseUrl"
          v-model:model="vision.model"
          v-model:dimensions="vision.dimensions"
          v-model:send-dimensions="vision.sendDimensions"
          v-model:api-key-action="vision.apiKeyAction"
          v-model:api-key="vision.apiKey"
          kind="vision"
          :stored="settings.vision"
          :can-store-api-keys="settings.canStoreApiKeys"
          :errors="visionErrors"
        />
        <ProviderFields
          :key="`embeddings-${settings.revision}`"
          v-model:enabled="embeddings.enabled"
          v-model:base-url="embeddings.baseUrl"
          v-model:model="embeddings.model"
          v-model:dimensions="embeddings.dimensions"
          v-model:send-dimensions="embeddings.sendDimensions"
          v-model:api-key-action="embeddings.apiKeyAction"
          v-model:api-key="embeddings.apiKey"
          v-model:sends-search-queries="sendsSearchQueries"
          kind="embeddings"
          :stored="settings.embeddings"
          :can-store-api-keys="settings.canStoreApiKeys"
          :errors="embeddingErrors"
        />
        <Alert v-if="saveError" variant="destructive">
          <AlertDescription>{{ saveError }}</AlertDescription>
        </Alert>
        <div class="flex flex-wrap items-center gap-3">
          <Button type="submit" class="h-10" :disabled="isSaving">
            {{ isSaving ? 'Saving…' : 'Save AI Providers' }}
          </Button>
          <p role="status" class="text-sm text-muted-foreground">{{ savedMessage }}</p>
        </div>
      </form>

      <div v-if="canRebuild" class="flex flex-col gap-2 border-t pt-4">
        <p class="text-sm text-pretty text-muted-foreground">
          Re-index after the provider’s model changed behind the same name, or to retry items whose
          embeddings failed. Changing the model here already re-indexes.
        </p>
        <div class="flex flex-wrap items-center gap-3">
          <Button
            type="button"
            variant="outline"
            class="h-10"
            :disabled="isRebuilding"
            @click="scheduleRebuild"
          >
            {{ isRebuilding ? 'Scheduling…' : 'Re-index Text Embeddings' }}
          </Button>
          <p role="status" class="text-sm text-muted-foreground">{{ rebuildMessage }}</p>
        </div>
        <p v-if="rebuildError" role="alert" class="text-sm text-destructive">
          {{ rebuildError }}
        </p>
      </div>
    </template>
  </section>
</template>
