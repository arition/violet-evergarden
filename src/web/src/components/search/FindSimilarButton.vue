<script setup lang="ts">
import { ScanSearch } from '@lucide/vue'
import { computed } from 'vue'
import { Button } from '@/components/ui/button'
import type { LibraryItemSummary } from '@/lib/libraryApi'
import { describeItemTitle } from '@/lib/libraryItemText'

const props = defineProps<{ item: LibraryItemSummary }>()

const emit = defineEmits<{
  /** The owner asked for captures that look like this item's image. */
  findSimilar: []
}>()

const title = computed(() => describeItemTitle(props.item))
</script>

<template>
  <!-- The hidden title tells screen reader users which of many identical buttons they are on. -->
  <Button type="button" variant="outline" size="sm" class="self-start" @click="emit('findSimilar')">
    <ScanSearch aria-hidden="true" />
    Find Similar<span class="sr-only"> to {{ title }}</span>
  </Button>
</template>
