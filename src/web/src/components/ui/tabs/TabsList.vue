<script setup lang="ts">
import type { TabsListProps as RekaTabsListProps } from 'reka-ui'
import type { HTMLAttributes } from 'vue'
import type { TabsListVariants } from '.'
import { reactiveOmit } from '@vueuse/core'
import { TabsList } from 'reka-ui'
import { cn } from '@/lib/utils'
import { tabsListVariants } from '.'

/** Props accepted by the `TabsList` trigger bar. */
interface TabsListProps extends RekaTabsListProps {
  class?: HTMLAttributes['class']
  variant?: TabsListVariants['variant']
}

const props = withDefaults(defineProps<TabsListProps>(), {
  variant: 'default',
})

const delegatedProps = reactiveOmit(props, 'class', 'variant')
</script>

<template>
  <TabsList
    data-slot="tabs-list"
    :data-variant="variant"
    v-bind="delegatedProps"
    :class="cn(tabsListVariants({ variant }), props.class)"
  >
    <slot />
  </TabsList>
</template>
