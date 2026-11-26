<script setup lang="ts">
import type { HTMLAttributes } from 'vue'
import { cn } from '@/lib/utils'

/** Props accepted by the `FieldDescription` helper text wrapper. */
interface FieldDescriptionProps {
  class?: HTMLAttributes['class']
}

const props = defineProps<FieldDescriptionProps>()
</script>

<template>
  <p
    data-slot="field-description"
    :class="
      cn(
        'text-left text-sm leading-normal font-normal text-muted-foreground group-has-data-horizontal/field:text-balance',
        'nth-last-2:-mt-1 last:mt-0',
        '[&>a]:underline [&>a]:underline-offset-4 [&>a:hover]:text-primary',
        props.class,
      )
    "
  >
    <slot />
  </p>
</template>
