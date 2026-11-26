<script setup lang="ts">
import type { HTMLAttributes } from 'vue'
import { cn } from '@/lib/utils'

/** Props accepted by the `AlertTitle` heading line. */
interface AlertTitleProps {
  class?: HTMLAttributes['class']
}

const props = defineProps<AlertTitleProps>()
</script>

<template>
  <div
    data-slot="alert-title"
    :class="
      cn(
        'font-heading font-medium group-has-[>svg]/alert:col-start-2 [&_a]:underline [&_a]:underline-offset-3 [&_a]:hover:text-foreground',
        props.class,
      )
    "
  >
    <slot />
  </div>
</template>
