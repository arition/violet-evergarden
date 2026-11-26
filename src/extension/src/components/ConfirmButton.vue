<script setup lang="ts">
import { useId, useTemplateRef } from 'vue'
import ActionButton from '@/components/ActionButton.vue'

/**
 * Button for an action that cannot be undone. It asks first in a native modal `<dialog>`,
 * which makes the page inert, closes on `Esc` and returns focus to the button. Cancel gets the
 * initial focus so pressing Enter by habit keeps the data.
 */
const props = defineProps<{
  title: string
  description: string
  confirmLabel: string
  disabled?: boolean
}>()

const emit = defineEmits<{ confirm: [] }>()

const dialog = useTemplateRef<HTMLDialogElement>('dialog')
const titleId = useId()
const descriptionId = useId()

function onClose() {
  const choice = dialog.value?.returnValue
  if (dialog.value) {
    // `Esc` sets no return value, and browsers differ on clearing the previous one.
    dialog.value.returnValue = ''
  }
  if (choice === 'confirm') {
    emit('confirm')
  }
}
</script>

<template>
  <ActionButton variant="danger" :disabled="props.disabled" @click="dialog?.showModal()">
    <slot />
  </ActionButton>
  <dialog
    ref="dialog"
    :aria-labelledby="titleId"
    :aria-describedby="descriptionId"
    class="m-auto w-[min(24rem,calc(100%-2rem))] rounded-xl border border-neutral-200 bg-white p-6 text-neutral-900 [&:modal]:overscroll-contain backdrop:overflow-hidden backdrop:overscroll-contain backdrop:bg-black/40 dark:border-neutral-800 dark:bg-neutral-900 dark:text-neutral-100"
    @close="onClose"
  >
    <div class="flex flex-col gap-4">
      <h1 :id="titleId" class="text-base font-semibold text-balance">{{ props.title }}</h1>
      <p :id="descriptionId" class="text-sm text-pretty text-neutral-600 dark:text-neutral-400">
        {{ props.description }}
      </p>
      <div class="flex flex-wrap justify-end gap-2">
        <ActionButton autofocus @click="dialog?.close('cancel')">Cancel</ActionButton>
        <ActionButton variant="danger" @click="dialog?.close('confirm')">
          {{ props.confirmLabel }}
        </ActionButton>
      </div>
    </div>
  </dialog>
</template>
