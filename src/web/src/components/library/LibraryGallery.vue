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
  <!--
    Multi-column layout packs tiles of different heights into columns while keeping DOM order,
    so keyboard and screen reader order stays newest first. Columns are at least 15rem wide.
  -->
  <ul aria-label="Items" class="columns-[15rem] gap-4">
    <motion.li
      v-for="item in items"
      :key="item.id"
      class="break-inside-avoid pb-4"
      :initial="arrivedIds.has(item.id) ? arrivalMotion.initial : false"
      :animate="arrivalMotion.animate"
      :transition="arrivalMotion.transition"
    >
      <article class="flex flex-col overflow-clip rounded-xl border bg-card text-card-foreground">
        <LibraryPreviewImage v-if="item.preview" :item="item" :preview="item.preview" />
        <div class="flex flex-col gap-2 p-3">
          <LibraryItemHeading :item="item" class="text-sm" />
          <p
            v-if="!item.preview && item.excerpt"
            class="line-clamp-5 text-sm text-pretty break-words text-muted-foreground"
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
      </article>
    </motion.li>
  </ul>
</template>
