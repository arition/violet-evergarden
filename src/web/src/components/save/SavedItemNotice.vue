<script setup lang="ts">
import { CircleCheck } from '@lucide/vue'
import { AnimatePresence, motion } from 'motion-v'
import { RouterLink } from 'vue-router'
import { stepMotion, stepTransition } from '@/lib/motion'

defineProps<{
  /** The item a save just created or updated, or `null` to show nothing. */
  itemId: string | null
  /** What was saved, read out when the notice appears. */
  label: string
}>()
</script>

<template>
  <!-- The live region stays in the page so screen readers announce the notice when it fills. -->
  <div role="status">
    <AnimatePresence :initial="false">
      <motion.p
        v-if="itemId"
        :key="itemId"
        v-bind="stepMotion"
        :transition="stepTransition"
        class="flex flex-wrap items-center gap-2 text-sm"
      >
        <CircleCheck aria-hidden="true" class="size-4 shrink-0 text-emerald-600" />
        <span>{{ label }}</span>
        <RouterLink
          :to="{ name: 'item', params: { id: itemId } }"
          class="font-medium underline underline-offset-4 hover:text-primary"
        >
          Open the saved item
        </RouterLink>
      </motion.p>
    </AnimatePresence>
  </div>
</template>
