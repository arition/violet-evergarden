<script setup lang="ts">
import type { HTMLAttributes } from 'vue'
import type { EmptyMediaVariants } from '.'
import { cn } from '@/lib/utils'
import { emptyMediaVariants } from '.'

/** Props accepted by the `EmptyMedia` icon or illustration container. */
interface EmptyMediaProps {
  class?: HTMLAttributes['class']
  variant?: EmptyMediaVariants['variant']
}

const props = withDefaults(defineProps<EmptyMediaProps>(), {
  variant: 'default',
})
</script>

<template>
  <div
    data-slot="empty-icon"
    :data-variant="variant"
    :class="cn(emptyMediaVariants({ variant }), props.class)"
  >
    <slot />
  </div>
</template>
