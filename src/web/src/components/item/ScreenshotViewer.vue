<script setup lang="ts">
import { ImageOff } from '@lucide/vue'
import { computed, shallowRef } from 'vue'
import { Empty, EmptyDescription, EmptyHeader, EmptyMedia, EmptyTitle } from '@/components/ui/empty'
import { screenshotUrl } from '@/lib/libraryApi'

/** Props accepted by the `ScreenshotViewer` panel. */
interface ScreenshotViewerProps {
  /** The Vault webpage whose stored full-page screenshot to show. */
  itemId: string
  /** The item's visible title, used in the image description. */
  title: string
}

const props = defineProps<ScreenshotViewerProps>()

const hasFailed = shallowRef(false)
const src = computed(() => screenshotUrl(props.itemId))
</script>

<template>
  <Empty v-if="hasFailed" class="border">
    <EmptyHeader>
      <EmptyMedia variant="icon">
        <ImageOff aria-hidden="true" />
      </EmptyMedia>
      <EmptyTitle><h3>The screenshot didn’t load</h3></EmptyTitle>
      <EmptyDescription
        >It may be missing on the server. The snapshot and reader views still
        work.</EmptyDescription
      >
    </EmptyHeader>
  </Empty>
  <!-- Full-page screenshots are tall, so the image scrolls inside its own frame at full width. -->
  <div
    v-else
    tabindex="0"
    role="group"
    :aria-label="`Screenshot of ${title}`"
    class="max-h-[75dvh] overflow-y-auto rounded-lg border bg-muted focus-visible:ring-2 focus-visible:ring-ring focus-visible:outline-none"
  >
    <img
      :src="src"
      :alt="`Full-page screenshot of ${title}`"
      referrerpolicy="no-referrer"
      decoding="async"
      class="block h-auto w-full"
      @error="hasFailed = true"
    />
  </div>
</template>
