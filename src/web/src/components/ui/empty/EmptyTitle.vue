<script setup lang="ts">
import type { HTMLAttributes } from 'vue'
import { cn } from '@/lib/utils'

/** Props accepted by the `EmptyTitle` heading wrapper. */
interface EmptyTitleProps {
  class?: HTMLAttributes['class']
}

const props = defineProps<EmptyTitleProps>()
</script>

<template>
  <div
    data-slot="empty-title"
    :class="cn('text-sm font-medium tracking-tight cn-font-heading', props.class)"
  >
    <slot />
  </div>
</template>
