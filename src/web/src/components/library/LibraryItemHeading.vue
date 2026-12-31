<script setup lang="ts">
import { computed } from 'vue'
import { RouterLink } from 'vue-router'
import type { LibraryItemSummary } from '@/lib/libraryApi'
import { describeItemTitle } from '@/lib/libraryItemText'

const props = defineProps<{ item: LibraryItemSummary }>()

const title = computed(() => describeItemTitle(props.item))
</script>

<template>
  <!--
    The link's ::after fills the nearest positioned ancestor, so a click anywhere on the card opens
    the item. The card must be `relative`, with its other controls raised above the link.
  -->
  <h3 class="min-w-0 font-medium text-pretty break-words">
    <RouterLink
      :to="{ name: 'item', params: { id: item.id } }"
      class="rounded-sm underline-offset-4 after:absolute after:inset-0 hover:underline focus-visible:ring-2 focus-visible:ring-ring focus-visible:outline-none"
      >{{ title }}</RouterLink
    >
  </h3>
</template>
