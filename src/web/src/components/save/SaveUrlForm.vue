<script setup lang="ts">
import { Globe } from '@lucide/vue'
import { nextTick, shallowRef, useId, useTemplateRef } from 'vue'
import SavedItemNotice from '@/components/save/SavedItemNotice.vue'
import { Button } from '@/components/ui/button'
import { FieldDescription, FieldLabel } from '@/components/ui/field'
import { Input } from '@/components/ui/input'
import { unreachableMessage } from '@/lib/authApi'
import { checkSaveUrl, describeSaveFailure, saveUrlToVault } from '@/lib/directSaveApi'
import { describeOwnerFailure } from '@/lib/ownerSession'

const emit = defineEmits<{
  /** The browser session ended; the parent should send the owner to sign in. */
  sessionEnded: []
}>()

const headingId = useId()
const inputId = useId()
const hintId = useId()
const errorId = useId()
const address = shallowRef('')
const errorMessage = shallowRef('')
const isSaving = shallowRef(false)
const savedItemId = shallowRef<string | null>(null)
const input = useTemplateRef<InstanceType<typeof Input>>('input')

/** Sends the address to the server, which fetches and archives the page in Vault. */
async function save() {
  if (isSaving.value) return
  savedItemId.value = null
  const submittedAddress = address.value
  const problem = checkSaveUrl(submittedAddress)
  if (problem !== null) {
    errorMessage.value = problem
    await nextTick()
    input.value?.$el.focus()
    return
  }
  errorMessage.value = ''
  isSaving.value = true
  try {
    const response = await saveUrlToVault(submittedAddress.trim())
    if (response.status === 200 && response.body !== null) {
      savedItemId.value = response.body.id
      // The owner may already be typing the next address.
      if (address.value === submittedAddress) address.value = ''
      return
    }
    if (response.status === 401) {
      const message = await describeOwnerFailure(response, () => emit('sessionEnded'))
      if (message !== null) errorMessage.value = message
      return
    }
    errorMessage.value = describeSaveFailure(response, 'url')
  } catch {
    errorMessage.value = unreachableMessage
  } finally {
    isSaving.value = false
  }
}
</script>

<template>
  <section :aria-labelledby="headingId" class="flex flex-col gap-4 rounded-xl border p-4">
    <div class="flex items-center gap-2">
      <Globe aria-hidden="true" class="size-5 text-muted-foreground" />
      <h2 :id="headingId" class="text-lg font-semibold">Save a webpage</h2>
    </div>
    <form
      method="post"
      novalidate
      :aria-labelledby="headingId"
      class="flex flex-col gap-3"
      @submit.prevent="save"
    >
      <FieldLabel :for="inputId">Page address</FieldLabel>
      <FieldDescription :id="hintId">
        Violet’s server fetches the page, keeps its readable text and archives a copy. It saves
        public pages only; for pages behind a sign-in, use the browser extension.
      </FieldDescription>
      <div class="flex flex-wrap gap-2">
        <Input
          :id="inputId"
          ref="input"
          v-model="address"
          name="url"
          type="url"
          inputmode="url"
          required
          autocomplete="off"
          autocapitalize="none"
          autocorrect="off"
          spellcheck="false"
          enterkeyhint="go"
          placeholder="https://example.org/article…"
          :aria-invalid="errorMessage ? true : undefined"
          :aria-describedby="errorMessage ? `${hintId} ${errorId}` : hintId"
          class="h-10 min-w-56 flex-1"
          @input="errorMessage = ''"
        />
        <Button type="submit" class="h-10" :disabled="isSaving">
          {{ isSaving ? 'Saving…' : 'Save Page' }}
        </Button>
      </div>
      <p v-if="isSaving" role="status" class="text-sm text-muted-foreground">
        Fetching the page. This can take up to 30 seconds.
      </p>
      <p v-if="errorMessage" :id="errorId" role="alert" class="text-sm text-destructive">
        {{ errorMessage }}
      </p>
    </form>
    <SavedItemNotice :item-id="savedItemId" label="Page saved to Vault." />
  </section>
</template>
