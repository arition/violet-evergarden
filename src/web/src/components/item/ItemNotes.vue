<script setup lang="ts">
import { shallowRef, useId, watch } from 'vue'
import { Button } from '@/components/ui/button'
import { Label } from '@/components/ui/label'
import { unreachableMessage } from '@/lib/authApi'
import { setItemNotes } from '@/lib/curationApi'
import { describeOwnerFailure } from '@/lib/ownerSession'

/** Notes from the current item. ItemView remounts this editor when the item changes. */
const props = defineProps<{ itemId: string; notes: string }>()
const emit = defineEmits<{ changed: []; sessionEnded: [] }>()
const inputId = useId()
const draft = shallowRef(props.notes)
const saved = shallowRef(props.notes)
const isSaving = shallowRef(false)
const message = shallowRef('')
const error = shallowRef('')

// A tag or collection change also refreshes the item. Keep any edits still in progress.
watch(
  () => props.notes,
  (notes) => {
    if (draft.value === saved.value) draft.value = notes
    saved.value = notes
  },
)

/** Save only the submitted text. The owner can keep typing while the request runs. */
async function save() {
  if (isSaving.value || draft.value === saved.value) return
  const submitted = draft.value
  isSaving.value = true
  error.value = ''
  message.value = ''
  try {
    const response = await setItemNotes(props.itemId, submitted)
    if (response.status === 204) {
      saved.value = submitted.trim()
      if (draft.value === submitted) {
        draft.value = saved.value
        message.value = saved.value ? 'Notes saved.' : 'Notes cleared.'
      }
      emit('changed')
    } else if (response.status === 404) {
      emit('changed')
    } else {
      error.value = (await describeOwnerFailure(response, () => emit('sessionEnded'))) ?? ''
    }
  } catch {
    error.value = unreachableMessage
  } finally {
    isSaving.value = false
  }
}
</script>

<template>
  <form class="flex flex-col gap-3" @submit.prevent="save">
    <Label :for="inputId" class="text-lg font-semibold">Notes</Label>
    <textarea
      :id="inputId"
      v-model="draft"
      name="notes"
      rows="3"
      maxlength="10000"
      class="w-full resize-y rounded-lg border border-input bg-transparent px-3 py-2 text-base outline-none focus-visible:border-ring focus-visible:ring-3 focus-visible:ring-ring/50 md:text-sm dark:bg-input/30"
      @input="
        message = '';
        error = ''
      "
    />
    <div class="flex flex-wrap items-center gap-3">
      <Button type="submit" size="sm" :disabled="isSaving || draft === saved">
        {{ isSaving ? 'Saving…' : 'Save Notes' }}
      </Button>
      <span v-if="message" role="status" class="text-sm">{{ message }}</span>
      <span v-if="error" role="alert" class="text-sm text-destructive">{{ error }}</span>
    </div>
  </form>
</template>
