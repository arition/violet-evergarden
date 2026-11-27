<script setup lang="ts">
import { nextTick, shallowRef, useId, useTemplateRef, watch } from 'vue'
import { Button } from '@/components/ui/button'
import {
  Dialog,
  DialogClose,
  DialogContent,
  DialogDescription,
  DialogFooter,
  DialogHeader,
  DialogTitle,
} from '@/components/ui/dialog'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import { unreachableMessage } from '@/lib/authApi'
import { maxCurationNameLength } from '@/lib/curationApi'
import type { OwnerApiResponse } from '@/lib/ownerApi'
import { describeOwnerFailure } from '@/lib/ownerSession'

/** Props accepted by the dialog that names a new collection or renames one. */
interface CollectionNameDialogProps {
  title: string
  description: string
  /** Text of the submit button, such as "Create Collection". */
  submitLabel: string
  /** Name filled in when the dialog opens: empty for a new collection, the current name for a rename. */
  initialName: string
  /** Sends the trimmed name to the server. Any `2xx` reply counts as saved. */
  save: (name: string) => Promise<OwnerApiResponse>
}

const props = defineProps<CollectionNameDialogProps>()
const open = defineModel<boolean>('open', { required: true })

const emit = defineEmits<{
  /**
   * The server saved the name, or `isGone` reports that another tab deleted the collection. Either
   * way the parent should reload the list.
   */
  saved: [name: string, isGone: boolean]
  /** The browser session ended; the parent should send the owner to sign in. */
  sessionEnded: []
}>()

const inputId = useId()
const errorId = useId()
const name = shallowRef('')
const errorMessage = shallowRef('')
const isSaving = shallowRef(false)
const input = useTemplateRef<InstanceType<typeof Input>>('input')

// Every opening starts from the given name with no leftover error.
watch(open, (isOpen) => {
  if (isOpen) {
    name.value = props.initialName
    errorMessage.value = ''
  }
})

/** Checks the name, sends it, and closes the dialog once the server has it. */
async function submit() {
  if (isSaving.value) return
  const trimmed = name.value.trim()
  if (trimmed === '') {
    errorMessage.value = 'Enter a collection name.'
    await nextTick()
    input.value?.$el.focus()
    return
  }
  isSaving.value = true
  errorMessage.value = ''
  try {
    const response = await props.save(trimmed)
    // A 404 means another tab deleted the collection; reloading the list shows that.
    if ((response.status >= 200 && response.status < 300) || response.status === 404) {
      open.value = false
      emit('saved', trimmed, response.status === 404)
      return
    }
    if (response.status === 400) {
      errorMessage.value = `Use a name of 1 to ${maxCurationNameLength} characters.`
      return
    }
    const message = await describeOwnerFailure(response, () => emit('sessionEnded'))
    if (message === null) {
      open.value = false
      return
    }
    errorMessage.value = message
  } catch {
    errorMessage.value = unreachableMessage
  } finally {
    isSaving.value = false
  }
}
</script>

<template>
  <Dialog v-model:open="open">
    <DialogContent>
      <form class="flex flex-col gap-4" novalidate @submit.prevent="submit">
        <DialogHeader>
          <DialogTitle>{{ title }}</DialogTitle>
          <DialogDescription>{{ description }}</DialogDescription>
        </DialogHeader>
        <div class="flex flex-col gap-2">
          <Label :for="inputId">Collection name</Label>
          <Input
            :id="inputId"
            ref="input"
            v-model="name"
            name="collection-name"
            autocomplete="off"
            :maxlength="maxCurationNameLength"
            :aria-invalid="errorMessage ? true : undefined"
            :aria-describedby="errorMessage ? errorId : undefined"
            @input="errorMessage = ''"
          />
          <p v-if="errorMessage" :id="errorId" role="alert" class="text-sm text-destructive">
            {{ errorMessage }}
          </p>
        </div>
        <DialogFooter>
          <DialogClose as-child>
            <Button type="button" variant="outline" :disabled="isSaving">Cancel</Button>
          </DialogClose>
          <Button type="submit" :disabled="isSaving">
            {{ isSaving ? 'Saving…' : submitLabel }}
          </Button>
        </DialogFooter>
      </form>
    </DialogContent>
  </Dialog>
</template>
