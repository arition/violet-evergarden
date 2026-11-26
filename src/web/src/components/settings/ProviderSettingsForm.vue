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
import { describeOwnerFailure } from '@/lib/ownerSession'
import {
  maxEmbeddingDimensions,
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

const headingId = useId()
const status = shallowRef<'loading' | 'ready' | 'error'>('loading')
const loadError = shallowRef('')
const settings = shallowRef<ProviderSettingsView | null>(null)
const vision = reactive<ProviderDraft>(emptyDraft())
const embeddings = reactive<ProviderDraft>(emptyDraft())
const visionErrors = shallowRef<ProviderFieldErrors>({})
const embeddingErrors = shallowRef<ProviderFieldErrors>({})
const isSaving = shallowRef(false)
const saveError = shallowRef('')
const savedMessage = shallowRef('')
const isRebuilding = shallowRef(false)
const rebuildMessage = shallowRef('')
const rebuildError = shallowRef('')
const form = useTemplateRef<HTMLFormElement>('form')

const statusText: Record<ProviderStatus, string> = {
  Off: 'Off',
  Active: 'Running',
  Inactive: 'Not running',
  Blocked: 'Blocked',
}

const statusDetail = computed(() => {
  switch (settings.value?.status) {
    case 'Off':
      return 'No provider is set up. Keyword search and the local visual model still work.'
    case 'Inactive':
      return 'The server is running a different provider configuration. Check that every server instance uses the same settings.'
    case 'Blocked':
      return 'A saved endpoint is no longer allowed by the server operator, or a saved API key can’t be read. Nothing is sent until the settings are saved again.'
    default:
      return ''
  }
})

/** Deployment-managed providers, listed read-only. */
const deployedProviders = computed(() => [
  { label: 'Image descriptions', provider: settings.value?.vision ?? null },
  { label: 'Text embeddings', provider: settings.value?.embeddings ?? null },
])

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
function resetDraft(draft: ProviderDraft, stored: ProviderView | null, allowed: string[]) {
  Object.assign(draft, {
    enabled: stored !== null,
    baseUrl: stored?.baseUrl ?? allowed[0] ?? '',
    model: stored?.model ?? '',
    dimensions: stored?.dimensions == null ? '' : String(stored.dimensions),
    sendDimensions: stored?.sendDimensions ?? false,
    apiKeyAction: stored?.hasApiKey ? 'keep' : 'clear',
    apiKey: '',
  } satisfies ProviderDraft)
}

/** Shows new server settings and resets both drafts to them. */
function apply(view: ProviderSettingsView) {
  settings.value = view
  resetDraft(vision, view.vision, view.allowedBaseUrls)
  resetDraft(embeddings, view.embeddings, view.allowedBaseUrls)
  visionErrors.value = {}
  embeddingErrors.value = {}
}

/** Reads the provider settings. */
async function load() {
  status.value = 'loading'
  try {
    const response = await readProviderSettings()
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

/** Checks one draft and turns it into a request, or records its field errors. */
function toInput(
  draft: ProviderDraft,
  kind: 'vision' | 'embeddings',
): { input: ProviderInput | null; errors: ProviderFieldErrors } {
  if (!draft.enabled) return { input: null, errors: {} }
  const errors: ProviderFieldErrors = {}
  const model = draft.model.trim()
  if (model === '' || model.length > 256) {
    errors.model = 'Enter the model name the provider expects.'
  }
  const input: ProviderInput = { baseUrl: draft.baseUrl, model, apiKeyAction: draft.apiKeyAction }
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
    if (!/^[\x21-\x7e]{1,1024}$/.test(draft.apiKey)) {
      errors.apiKey = 'Paste the key: up to 1,024 characters, without spaces.'
    }
    input.apiKey = draft.apiKey
  }
  return { input, errors }
}

/** Saves both providers, or moves focus to the first field that needs fixing. */
async function save() {
  if (isSaving.value) return
  saveError.value = ''
  savedMessage.value = ''
  const visionResult = toInput(vision, 'vision')
  const embeddingResult = toInput(embeddings, 'embeddings')
  visionErrors.value = visionResult.errors
  embeddingErrors.value = embeddingResult.errors
  if (Object.keys(visionResult.errors).length + Object.keys(embeddingResult.errors).length > 0) {
    await nextTick()
    form.value?.querySelector<HTMLElement>('[aria-invalid="true"]')?.focus()
    return
  }
  isSaving.value = true
  try {
    const response = await saveProviderSettings({
      vision: visionResult.input,
      embeddings: embeddingResult.input,
    })
    if (response.status === 200 && response.body !== null) {
      apply(response.body)
      savedMessage.value = 'AI provider settings saved.'
      return
    }
    const message =
      response.status === 400 || response.status === 409
        ? (readProblemDetail(response) ?? 'Violet didn’t accept these provider settings.')
        : response.status === 503
          ? (readProblemDetail(response) ?? describeAuthFailure(response))
          : await describeOwnerFailure(response, () => emit('sessionEnded'))
    if (message !== null) saveError.value = message
  } catch {
    saveError.value = unreachableMessage
  } finally {
    isSaving.value = false
  }
}

/** Schedules re-embedding of stored text with the active embedding model. */
async function rebuild() {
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

onMounted(load)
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

    <div v-if="status === 'loading'" class="flex flex-col gap-3">
      <p role="status" class="sr-only">Loading AI provider settings…</p>
      <Skeleton class="h-5 w-48 motion-reduce:animate-none" aria-hidden="true" />
      <Skeleton class="h-40 w-full motion-reduce:animate-none" aria-hidden="true" />
    </div>

    <Alert v-else-if="status === 'error'" variant="destructive">
      <AlertDescription class="flex flex-col items-start gap-2">
        <span>{{ loadError }}</span>
        <Button type="button" variant="outline" size="sm" @click="load">Try Again</Button>
      </AlertDescription>
    </Alert>

    <template v-else-if="settings">
      <div class="flex flex-col gap-1">
        <p class="flex flex-wrap items-center gap-2 text-sm">
          <span class="font-medium">Status:</span>
          <Badge :variant="settings.status === 'Blocked' ? 'destructive' : 'secondary'">
            {{ statusText[settings.status] }}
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
        <p class="text-sm text-pretty text-muted-foreground">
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
          The server’s DeepEnrichment configuration is invalid. Ask the operator to use either
          deployment provider settings or an owner allowlist
          (<code>DeepEnrichment__OwnerSettings__AllowedBaseUrls</code>), not both, and check the API
          log.
        </AlertDescription>
      </Alert>

      <div v-else-if="settings.management === 'Deployment'" class="flex flex-col gap-3">
        <p class="text-sm text-pretty">
          The server’s deployment configuration manages these providers, so they can’t be changed
          here. To let you choose providers in Settings, the operator lists the allowed endpoints in
          <code>DeepEnrichment__OwnerSettings__AllowedBaseUrls</code>.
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
          :allowed-base-urls="settings.allowedBaseUrls"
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
          kind="embeddings"
          :stored="settings.embeddings"
          :allowed-base-urls="settings.allowedBaseUrls"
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
            @click="rebuild"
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
