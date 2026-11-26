<script setup lang="ts">
import { AnimatePresence, motion } from 'motion-v'
import { computed, shallowRef, useId, watch } from 'vue'
import PasswordInput from '@/components/PasswordInput.vue'
import { FieldDescription, FieldLabel } from '@/components/ui/field'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import { NativeSelect, NativeSelectOption } from '@/components/ui/native-select'
import { RadioGroup, RadioGroupItem } from '@/components/ui/radio-group'
import { Switch } from '@/components/ui/switch'
import { stepMotion, stepTransition } from '@/lib/motion'
import { maxEmbeddingDimensions } from '@/lib/settingsApi'
import type { ApiKeyAction, ProviderView } from '@/lib/settingsApi'

/** Field errors the parent found when the owner tried to save. */
export interface ProviderFieldErrors {
  model?: string
  dimensions?: string
  apiKey?: string
}

const props = defineProps<{
  /** Which operation these fields configure. */
  kind: 'vision' | 'embeddings'
  /** What the server holds now, used to decide whether the saved key can be kept. */
  stored: ProviderView | null
  /** Endpoints the operator allows, in canonical form. */
  allowedBaseUrls: string[]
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

const ids = {
  enabled: useId(),
  enabledHint: useId(),
  endpoint: useId(),
  endpointHint: useId(),
  model: useId(),
  modelError: useId(),
  dimensions: useId(),
  dimensionsHint: useId(),
  dimensionsError: useId(),
  sendDimensions: useId(),
  sendDimensionsHint: useId(),
  keyLegend: useId(),
  keyHint: useId(),
  key: useId(),
  keyError: useId(),
}

const title = computed(() => (props.kind === 'vision' ? 'Image descriptions' : 'Text embeddings'))
const sharing = computed(() =>
  props.kind === 'vision'
    ? 'Sends the main image of each Vault item, without its address, to describe it and suggest tags.'
    : 'Sends the readable text and image descriptions of Vault items to build semantic search vectors.',
)
const isHttp = computed(() => baseUrl.value.startsWith('http:'))
/** A saved key stays bound to the endpoint it was entered for. */
const canKeepKey = computed(
  () => props.stored?.hasApiKey === true && props.stored.baseUrl === baseUrl.value,
)
const canEnterKey = computed(() => props.canStoreApiKeys && !isHttp.value)
const keyNote = shallowRef('')

// A saved key never follows a changed endpoint, so "keep" turns into "no key" with a note.
watch(baseUrl, () => {
  if (apiKeyAction.value === 'keep' && !canKeepKey.value && props.stored?.hasApiKey) {
    apiKeyAction.value = 'clear'
    keyNote.value =
      'The saved key belongs to the previous endpoint. Enter a key for this one if it needs one.'
  } else if (canKeepKey.value) {
    keyNote.value = ''
  }
  if (apiKeyAction.value === 'replace' && !canEnterKey.value) {
    apiKeyAction.value = 'clear'
  }
})

const keyHint = computed(() => {
  if (isHttp.value) return 'Keys are sent only over HTTPS, so this private HTTP endpoint gets none.'
  if (!props.canStoreApiKeys)
    return 'This server has no key storage, so choose an endpoint that needs no key.'
  return 'The key is stored encrypted for this endpoint only and is never shown again.'
})

/** Joins the IDs of a field's hint and, when present, its error. */
function describedBy(hintId: string | null, errorId: string, error: string | undefined) {
  return [hintId, error ? errorId : null].filter((id) => id !== null).join(' ') || undefined
}
</script>

<template>
  <fieldset class="flex min-w-0 flex-col gap-4 rounded-xl border p-4">
    <legend class="px-1 font-medium">{{ title }}</legend>
    <div class="flex items-start gap-3">
      <Switch
        :id="ids.enabled"
        v-model="enabled"
        :aria-describedby="ids.enabledHint"
        class="mt-0.5"
      />
      <div class="flex flex-col gap-1">
        <FieldLabel :for="ids.enabled">Use a provider for {{ title.toLowerCase() }}</FieldLabel>
        <FieldDescription :id="ids.enabledHint">{{ sharing }}</FieldDescription>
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
            The server operator decides which OpenAI-compatible endpoints can be used.
          </FieldDescription>
          <NativeSelect
            :id="ids.endpoint"
            v-model="baseUrl"
            :name="`${kind}-endpoint`"
            :aria-describedby="ids.endpointHint"
            class="w-full max-w-full [&_[data-slot=native-select]]:h-10"
          >
            <NativeSelectOption v-for="url in allowedBaseUrls" :key="url" :value="url">
              {{ url }}
            </NativeSelectOption>
          </NativeSelect>
        </div>

        <div class="flex flex-col gap-2">
          <FieldLabel :for="ids.model">Model name</FieldLabel>
          <Input
            :id="ids.model"
            v-model="model"
            :name="`${kind}-model`"
            maxlength="256"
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
              <RadioGroupItem :id="`${ids.key}-replace`" value="replace" :disabled="!canEnterKey" />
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
              maxlength="1024"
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
