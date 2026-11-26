<script setup lang="ts">
import type { HTMLAttributes } from 'vue'
import { cn } from '@/lib/utils'

/** Props accepted by the `EmptyHeader` group inside an empty state. */
interface EmptyHeaderProps {
  class?: HTMLAttributes['class']
}

const props = defineProps<EmptyHeaderProps>()
</script>

<template>
  <div
    data-slot="empty-header"
    :class="cn('gap-2 flex max-w-sm flex-col items-center', props.class)"
  >
    <slot />
  </div>
</template>
