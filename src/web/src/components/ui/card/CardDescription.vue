<script setup lang="ts">
import type { HTMLAttributes } from 'vue'
import { cn } from '@/lib/utils'

/** Props accepted by the `CardDescription` subtitle wrapper. */
interface CardDescriptionProps {
  class?: HTMLAttributes['class']
}

const props = defineProps<CardDescriptionProps>()
</script>

<template>
  <div data-slot="card-description" :class="cn('text-muted-foreground text-sm', props.class)">
    <slot />
  </div>
</template>
