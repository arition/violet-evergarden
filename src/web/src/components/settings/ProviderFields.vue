<script setup lang="ts">
import { AnimatePresence, motion } from 'motion-v'
import { computed, shallowRef, useId, watch } from 'vue'
import PasswordInput from '@/components/PasswordInput.vue'
import { FieldDescription, FieldLabel } from '@/components/ui/field'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import { RadioGroup, RadioGroupItem } from '@/components/ui/radio-group'
import { Switch } from '@/components/ui/switch'
import { stepMotion, stepTransition } from '@/lib/motion'
import {
  canonicalProviderBaseUrl,
  maxEmbeddingDimensions,
  maxProviderApiKeyLength,
  maxProviderBaseUrlLength,
  maxProviderModelLength,
} from '@/lib/settingsApi'
import type { ApiKeyAction, ProviderView } from '@/lib/settingsApi'

/** Field errors the parent found when the owner tried to save. */
export interface ProviderFieldErrors {
  baseUrl?: string
  model?: string
  dimensions?: string
  apiKey?: string
}

const props = defineProps<{
  /** Which operation these fields configure. */
  kind: 'vision' | 'embeddings'
  /** What the server holds now, used to decide whether the saved key can be kept. */
  stored: ProviderView | null
  /** Whether the server can store an API key at all. */
  canStoreApiKeys: boolean
  errors: ProviderFieldErrors
}>()

const enabled = defineModel<boolean>('enabled', { required: true })
const baseUrl = defineModel<string>('baseUrl', { required: true })
const model = defineModel<string>('model', { required: true })
const dimensions = defineModel<string | number>('dimensions', { required: true })
const sendDimensions = defineModel<boolean>('sendDimensions', { required: true })
const apiKeyAction = defineModel<ApiKeyAction>('apiKeyAction', { required: true })
const apiKey = defineModel<string>('apiKey', { required: true })
/** Whether search sends query text to this provider. Shown and bound for embeddings only. */
const sendsSearchQueries = defineModel<boolean>('sendsSearchQueries', { default: false })

const ids = {
  enabled: useId(),
  enabledHint: useId(),
  endpoint: useId(),
  endpointHint: useId(),
  endpointError: useId(),
  model: useId(),
  modelError: useId(),
  dimensions: useId(),
  dimensionsHint: useId(),
  dimensionsError: useId(),
  sendDimensions: useId(),
  sendDimensionsHint: useId(),
  searchQueries: useId(),
  searchQueriesHint: useId(),
  keyLegend: useId(),
  keyHint: useId(),
  key: useId(),
  keyError: useId(),
}

const providerCopy = {
  vision: {
    title: 'Image descriptions',
    sharing:
      'Sends the main image of each Vault item, without its address, to describe it and suggest tags.',
    route: 'chat/completions',
  },
  embeddings: {
    title: 'Text embeddings',
    sharing:
      'Sends the readable text and image descriptions of Vault items to build semantic search vectors.',
    route: 'embeddings',
  },
} as const

const copy = computed(() => providerCopy[props.kind])
const storedKeyEndpoint = computed(() =>
  props.stored?.hasApiKey ? canonicalProviderBaseUrl(props.stored.baseUrl) : null,
)
/**
 * A saved key stays bound to the endpoint it was entered for. Both sides are compared in the
 * server's canonical form, so a missing trailing slash, default port or different host casing
 * still counts as the same endpoint.
 */
const canKeepKey = computed(
  () =>
    storedKeyEndpoint.value !== null &&
    canonicalProviderBaseUrl(baseUrl.value.trim()) === storedKeyEndpoint.value,
)
const keyNote = shallowRef('')

// A saved key never follows a changed endpoint, so "keep" turns into "no key" with a note.
watch(canKeepKey, (canKeep) => {
  if (canKeep) {
    keyNote.value = ''
  } else if (apiKeyAction.value === 'keep') {
    apiKeyAction.value = 'clear'
    keyNote.value =
      'The saved key belongs to the previous endpoint. Enter a key for this one if it needs one.'
  }
})

const keyHint = computed(() =>
  props.canStoreApiKeys
    ? 'The key is stored encrypted for this endpoint only and is never shown again. Over http:// it travels unencrypted, so use HTTP only on a network you trust.'
    : 'This server can’t store API keys right now, so choose an endpoint that needs no key.',
)

/** Joins the IDs of a field's hint and, when present, its error. */
function describedBy(
  hintId: string | null,
  errorId: string,
  error: string | undefined,
): string | undefined {
  return [hintId, error ? errorId : null].filter((id) => id !== null).join(' ') || undefined
}
</script>

<template>
  <fieldset class="flex min-w-0 flex-col gap-4 rounded-xl border p-4">
    <legend class="px-1 font-medium">{{ copy.title }}</legend>
    <div class="flex items-start gap-3">
      <Switch
        :id="ids.enabled"
        v-model="enabled"
        :aria-describedby="ids.enabledHint"
        class="mt-0.5"
      />
      <div class="flex flex-col gap-1">
        <FieldLabel :for="ids.enabled">
          Use a provider for {{ copy.title.toLowerCase() }}
        </FieldLabel>
        <FieldDescription :id="ids.enabledHint">{{ copy.sharing }}</FieldDescription>
      </div>
    </div>

    <AnimatePresence :initial="false">
      <motion.div
        v-if="enabled"
        key="fields"
        v-bind="stepMotion"
        :transition="stepTransition"
        class="flex flex-col gap-4"
      >
        <div class="flex flex-col gap-2">
          <FieldLabel :for="ids.endpoint">Endpoint</FieldLabel>
          <FieldDescription :id="ids.endpointHint">
            The base URL of an OpenAI-compatible API, starting with <code>https://</code> or
            <code>http://</code>. Violet adds <code>{{ copy.route }}</code> to it.
          </FieldDescription>
          <Input
            :id="ids.endpoint"
            v-model="baseUrl"
            :name="`${kind}-endpoint`"
            type="url"
            inputmode="url"
            placeholder="https://api.openai.com/v1"
            required
            :maxlength="maxProviderBaseUrlLength"
            autocomplete="off"
            autocapitalize="none"
            autocorrect="off"
            spellcheck="false"
            :aria-invalid="errors.baseUrl ? true : undefined"
            :aria-describedby="describedBy(ids.endpointHint, ids.endpointError, errors.baseUrl)"
            class="h-10 font-mono"
          />
          <p v-if="errors.baseUrl" :id="ids.endpointError" class="text-sm text-destructive">
            {{ errors.baseUrl }}
          </p>
        </div>

        <div class="flex flex-col gap-2">
          <FieldLabel :for="ids.model">Model name</FieldLabel>
          <Input
            :id="ids.model"
            v-model="model"
            :name="`${kind}-model`"
            :maxlength="maxProviderModelLength"
            required
            autocomplete="off"
            autocapitalize="none"
            autocorrect="off"
            spellcheck="false"
            :aria-invalid="errors.model ? true : undefined"
            :aria-describedby="describedBy(null, ids.modelError, errors.model)"
            class="h-10"
          />
          <p v-if="errors.model" :id="ids.modelError" class="text-sm text-destructive">
            {{ errors.model }}
          </p>
        </div>

        <template v-if="kind === 'embeddings'">
          <div class="flex flex-col gap-2">
            <FieldLabel :for="ids.dimensions">Dimensions</FieldLabel>
            <FieldDescription :id="ids.dimensionsHint">
              The length of each vector the model returns, from 1 to
              {{ maxEmbeddingDimensions.toLocaleString() }}. Changing the endpoint, model or
              dimensions re-indexes Vault text in the background.
            </FieldDescription>
            <Input
              :id="ids.dimensions"
              v-model="dimensions"
              name="embeddings-dimensions"
              type="number"
              inputmode="numeric"
              min="1"
              :max="maxEmbeddingDimensions"
              step="1"
              required
              autocomplete="off"
              :aria-invalid="errors.dimensions ? true : undefined"
              :aria-describedby="
                describedBy(ids.dimensionsHint, ids.dimensionsError, errors.dimensions)
              "
              class="h-10 w-32"
            />
            <p v-if="errors.dimensions" :id="ids.dimensionsError" class="text-sm text-destructive">
              {{ errors.dimensions }}
            </p>
          </div>
          <div class="flex items-start gap-3">
            <Switch
              :id="ids.sendDimensions"
              v-model="sendDimensions"
              :aria-describedby="ids.sendDimensionsHint"
              class="mt-0.5"
            />
            <div class="flex flex-col gap-1">
              <FieldLabel :for="ids.sendDimensions"
                >Send the dimensions with each request</FieldLabel
              >
              <FieldDescription :id="ids.sendDimensionsHint">
                Turn this on only for providers that accept a <code>dimensions</code> field.
              </FieldDescription>
            </div>
          </div>
          <div class="flex items-start gap-3">
            <Switch
              :id="ids.searchQueries"
              v-model="sendsSearchQueries"
              :aria-describedby="ids.searchQueriesHint"
              class="mt-0.5"
            />
            <div class="flex flex-col gap-1">
              <FieldLabel :for="ids.searchQueries">Use this provider for search queries</FieldLabel>
              <FieldDescription :id="ids.searchQueriesHint">
                Search on the website and in Telegram sends your search words here to find Vault
                items by meaning. When off, search words stay on the server. Changing this applies
                at once and doesn’t re-index Vault.
              </FieldDescription>
            </div>
          </div>
        </template>

        <div role="group" :aria-labelledby="ids.keyLegend" class="flex flex-col gap-2">
          <p :id="ids.keyLegend" class="text-sm font-medium">API key</p>
          <p :id="ids.keyHint" class="text-sm text-pretty text-muted-foreground">{{ keyHint }}</p>
          <RadioGroup
            v-model="apiKeyAction"
            :name="`${kind}-api-key-action`"
            :aria-describedby="ids.keyHint"
            class="gap-2"
          >
            <div v-if="canKeepKey" class="flex items-center gap-2">
              <RadioGroupItem :id="`${ids.key}-keep`" value="keep" />
              <Label :for="`${ids.key}-keep`" class="font-normal">Keep the saved key</Label>
            </div>
            <div class="flex items-center gap-2">
              <RadioGroupItem
                :id="`${ids.key}-replace`"
                value="replace"
                :disabled="!canStoreApiKeys"
              />
              <Label :for="`${ids.key}-replace`" class="font-normal">
                {{ stored?.hasApiKey ? 'Enter a new key' : 'Enter a key' }}
              </Label>
            </div>
            <div class="flex items-center gap-2">
              <RadioGroupItem :id="`${ids.key}-clear`" value="clear" />
              <Label :for="`${ids.key}-clear`" class="font-normal">
                {{ stored?.hasApiKey ? 'Remove the key' : 'No key' }}
              </Label>
            </div>
          </RadioGroup>
          <p v-if="keyNote" role="status" class="text-sm text-pretty">{{ keyNote }}</p>
          <div v-if="apiKeyAction === 'replace'" class="flex flex-col gap-2">
            <FieldLabel :for="ids.key">New API key</FieldLabel>
            <PasswordInput
              :id="ids.key"
              v-model="apiKey"
              value-name="API key"
              :name="`${kind}-api-key`"
              required
              :maxlength="maxProviderApiKeyLength"
              autocomplete="off"
              autocapitalize="none"
              autocorrect="off"
              spellcheck="false"
              :aria-invalid="errors.apiKey ? true : undefined"
              :aria-describedby="describedBy(ids.keyHint, ids.keyError, errors.apiKey)"
              class="font-mono"
            />
            <p v-if="errors.apiKey" :id="ids.keyError" class="text-sm text-destructive">
              {{ errors.apiKey }}
            </p>
          </div>
        </div>
      </motion.div>
    </AnimatePresence>
  </fieldset>
</template>
