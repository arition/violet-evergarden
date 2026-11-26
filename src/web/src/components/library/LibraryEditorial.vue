<script setup lang="ts">
import { motion } from 'motion-v'
import LibraryItemHeading from '@/components/library/LibraryItemHeading.vue'
import LibraryItemMeta from '@/components/library/LibraryItemMeta.vue'
import LibraryPreviewImage from '@/components/library/LibraryPreviewImage.vue'
import FindSimilarButton from '@/components/search/FindSimilarButton.vue'
import type { LibraryItem } from '@/lib/libraryApi'
import { arrivalMotion } from '@/lib/motion'

defineProps<{
  items: LibraryItem[]
  /** Items added by a live update, which fade in instead of appearing at once. */
  arrivedIds: ReadonlySet<string>
}>()

const emit = defineEmits<{
  /** The owner asked for captures that look like this item's preview image. */
  findSimilar: [item: LibraryItem]
}>()
</script>

<template>
  <ol aria-label="Items" class="mx-auto flex w-full max-w-3xl flex-col gap-3">
    <motion.li
      v-for="item in items"
      :key="item.id"
      :initial="arrivedIds.has(item.id) ? arrivalMotion.initial : false"
      :animate="arrivalMotion.animate"
      :transition="arrivalMotion.transition"
    >
      <article
        class="grid gap-4 rounded-xl border bg-card p-4 text-card-foreground sm:grid-cols-[minmax(0,1fr)_8rem]"
      >
        <div class="flex min-w-0 flex-col gap-2">
          <LibraryItemHeading :item="item" class="text-base" />
          <p
            v-if="item.excerpt"
            class="line-clamp-3 text-sm text-pretty break-words text-muted-foreground"
          >
            {{ item.excerpt }}
          </p>
          <LibraryItemMeta :item="item" />
          <FindSimilarButton
            v-if="item.preview"
            :item="item"
            @find-similar="emit('findSimilar', item)"
          />
        </div>
        <div
          v-if="item.preview"
          class="aspect-[4/3] overflow-clip rounded-lg sm:row-start-1 sm:col-start-2"
        >
          <LibraryPreviewImage :item="item" :preview="item.preview" fill />
        </div>
      </article>
    </motion.li>
  </ol>
</template>
