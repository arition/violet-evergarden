<script setup lang="ts">
import { ImageOff } from '@lucide/vue'
import { computed, shallowRef, watch } from 'vue'
import { thumbnailUrl } from '@/lib/libraryApi'
import type { LibraryItemSummary, LibraryPreview } from '@/lib/libraryApi'
import { describePreviewAlt } from '@/lib/libraryItemText'
import { cn } from '@/lib/utils'

const props = defineProps<{
  item: LibraryItemSummary
  preview: LibraryPreview
  /** Crops the preview to fill a parent of fixed size instead of keeping its own aspect ratio. */
  fill?: boolean
}>()

const hasFailed = shallowRef(false)
const alt = computed(() => describePreviewAlt(props.item))

// Retry loading if enrichment swaps in a thumbnail or attaches a new primary asset.
watch(
  () => [props.preview.assetId, props.preview.hasThumbnail],
  () => {
    hasFailed.value = false
  },
)
</script>

<template>
  <!-- The width and height attributes reserve the image's aspect ratio before it loads. -->
  <img
    v-if="preview.hasThumbnail && !hasFailed"
    :src="thumbnailUrl(preview.assetId)"
    :width="preview.width"
    :height="preview.height"
    :alt="alt"
    loading="lazy"
    decoding="async"
    referrerpolicy="no-referrer"
    :class="cn('block w-full bg-muted object-cover', fill ? 'h-full' : 'h-auto')"
    @error="hasFailed = true"
  />
  <div
    v-else
    :class="
      cn(
        'flex w-full flex-col items-center justify-center gap-2 bg-muted p-3 text-center text-xs text-muted-foreground',
        fill && 'h-full',
      )
    "
    :style="fill ? undefined : { aspectRatio: `${preview.width} / ${preview.height}` }"
  >
    <ImageOff aria-hidden="true" class="size-5" />
    <span>No preview yet</span>
  </div>
</template>
