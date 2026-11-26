<script setup lang="ts">
import type { HTMLAttributes } from 'vue'
import { cn } from '@/lib/utils'

/** Props accepted by the `CardFooter` action bar. */
interface CardFooterProps {
  class?: HTMLAttributes['class']
}

const props = defineProps<CardFooterProps>()
</script>

<template>
  <div
    data-slot="card-footer"
    :class="
      cn(
        'bg-muted/50 rounded-b-xl border-t p-4 group-data-[size=sm]/card:p-3 flex items-center',
        props.class,
      )
    "
  >
    <slot />
  </div>
</template>
