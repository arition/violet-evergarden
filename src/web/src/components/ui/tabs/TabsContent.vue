<script setup lang="ts">
import type { TabsContentProps as RekaTabsContentProps } from 'reka-ui'
import type { HTMLAttributes } from 'vue'
import { reactiveOmit } from '@vueuse/core'
import { TabsContent } from 'reka-ui'
import { cn } from '@/lib/utils'

/** Props accepted by one panel inside `Tabs`. */
interface TabsContentProps extends RekaTabsContentProps {
  class?: HTMLAttributes['class']
}

const props = defineProps<TabsContentProps>()

const delegatedProps = reactiveOmit(props, 'class')
</script>

<template>
  <TabsContent
    data-slot="tabs-content"
    :class="cn('text-sm flex-1 outline-none', props.class)"
    v-bind="delegatedProps"
  >
    <slot />
  </TabsContent>
</template>
