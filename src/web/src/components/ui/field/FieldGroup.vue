<script setup lang="ts">
import type { HTMLAttributes } from 'vue'
import { cn } from '@/lib/utils'

/** Props accepted by the `FieldGroup` vertical stack. */
interface FieldGroupProps {
  class?: HTMLAttributes['class']
}

const props = defineProps<FieldGroupProps>()
</script>

<template>
  <div
    data-slot="field-group"
    :class="
      cn(
        'gap-5 data-[slot=checkbox-group]:gap-3 *:data-[slot=field-group]:gap-4 group/field-group @container/field-group flex w-full flex-col',
        props.class,
      )
    "
  >
    <slot />
  </div>
</template>
