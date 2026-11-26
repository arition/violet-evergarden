<script setup lang="ts">
import type { ToggleGroupRootEmits, ToggleGroupRootProps } from 'reka-ui'
import type { HTMLAttributes } from 'vue'
import type { ToggleVariants } from '@/components/ui/toggle'
import { reactiveOmit } from '@vueuse/core'
import { ToggleGroupRoot, useForwardPropsEmits } from 'reka-ui'
import { provide, reactive, toRef } from 'vue'
import { cn } from '@/lib/utils'
import { toggleGroupContextKey } from '.'

/** Props accepted by the `ToggleGroup` single- or multiple-selection container. */
interface ToggleGroupProps extends ToggleGroupRootProps {
  class?: HTMLAttributes['class']
  variant?: ToggleVariants['variant']
  size?: ToggleVariants['size']
  spacing?: number
}

const props = withDefaults(defineProps<ToggleGroupProps>(), {
  spacing: 0,
})

const emits = defineEmits<ToggleGroupRootEmits>()

provide(
  toggleGroupContextKey,
  reactive({
    variant: toRef(() => props.variant),
    size: toRef(() => props.size),
    spacing: toRef(() => props.spacing),
  }),
)

const delegatedProps = reactiveOmit(props, 'class', 'size', 'variant', 'spacing')
const forwarded = useForwardPropsEmits(delegatedProps, emits)
</script>

<template>
  <ToggleGroupRoot
    v-slot="slotProps"
    data-slot="toggle-group"
    :data-size="size"
    :data-variant="variant"
    :data-spacing="spacing"
    :style="{
      '--gap': spacing,
    }"
    v-bind="forwarded"
    :class="
      cn(
        'rounded-lg data-[size=sm]:rounded-[min(var(--radius-md),10px)] group/toggle-group flex w-fit flex-row items-center gap-[--spacing(var(--gap))] data-vertical:flex-col data-vertical:items-stretch',
        props.class,
      )
    "
  >
    <slot v-bind="slotProps" />
  </ToggleGroupRoot>
</template>
