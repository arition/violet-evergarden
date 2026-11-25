<script setup lang="ts">
import { AnimatePresence, MotionConfig, motion } from 'motion-v'
import { shallowRef, useId } from 'vue'
import { Button } from '@/components/ui/button'

/** Enter and exit timing for the tier summary: 200ms on a fast-settling ease-out curve. */
const tierSummaryTransition = { duration: 0.2, ease: [0.22, 1, 0.36, 1] } as const

const isTierSummaryOpen = shallowRef(false)
const tierSummaryId = useId()

/** Toggles whether the Stream and Vault tier summary is expanded. */
function toggleTierSummary() {
  isTierSummaryOpen.value = !isTierSummaryOpen.value
}
</script>

<template>
  <!-- With reduced-motion="user", motion components skip transform animation when the OS asks for reduced motion and keep the opacity fade. -->
  <MotionConfig reduced-motion="user">
    <main class="flex min-h-dvh flex-col items-center justify-center gap-6 p-6 text-center">
      <header class="flex flex-col gap-2">
        <h1 class="text-3xl font-semibold tracking-tight text-balance">Violet Evergarden</h1>
        <p class="max-w-prose text-pretty text-muted-foreground">
          Self-hosted memory for the webpages and images you browse.
        </p>
      </header>

      <Button
        variant="outline"
        :aria-expanded="isTierSummaryOpen"
        :aria-controls="tierSummaryId"
        @click="toggleTierSummary"
      >
        Capture Tiers
      </Button>

      <AnimatePresence>
        <motion.div
          v-if="isTierSummaryOpen"
          :id="tierSummaryId"
          key="tier-summary"
          class="w-full max-w-md rounded-lg border p-4 text-left"
          :initial="{ opacity: 0, y: -4 }"
          :animate="{ opacity: 1, y: 0 }"
          :exit="{ opacity: 0, y: -4 }"
          :transition="tierSummaryTransition"
        >
          <dl class="flex flex-col gap-3">
            <div class="flex flex-col gap-1">
              <dt class="font-medium">Stream</dt>
              <dd class="text-sm text-muted-foreground">
                Pages and images seen while browsing, kept for a rolling retention window.
              </dd>
            </div>
            <div class="flex flex-col gap-1">
              <dt class="font-medium">Vault</dt>
              <dd class="text-sm text-muted-foreground">
                Items you save on purpose, kept permanently with an HTML snapshot.
              </dd>
            </div>
          </dl>
        </motion.div>
      </AnimatePresence>
    </main>
  </MotionConfig>
</template>
