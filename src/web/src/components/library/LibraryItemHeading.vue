<script setup lang="ts">
import { ExternalLink } from '@lucide/vue'
import { computed } from 'vue'
import { toExternalHref } from '@/lib/externalLink'
import type { LibraryItemSummary } from '@/lib/libraryApi'
import { describeItemTitle } from '@/lib/libraryItemText'

const props = defineProps<{ item: LibraryItemSummary }>()

const href = computed(() => toExternalHref(props.item.canonicalUrl))
const title = computed(() => describeItemTitle(props.item))
</script>

<template>
  <!-- Item detail arrives later, so the heading links to the captured original when its URL is http(s). -->
  <h3 class="min-w-0 font-medium text-pretty break-words">
    <a
      v-if="href"
      :href="href"
      target="_blank"
      rel="noopener noreferrer"
      referrerpolicy="no-referrer"
      class="rounded-sm underline-offset-4 hover:underline focus-visible:ring-2 focus-visible:ring-ring focus-visible:outline-none"
    >
      {{ title }}
      <ExternalLink
        aria-hidden="true"
        class="inline size-3.5 align-baseline text-muted-foreground"
      />
      <span class="sr-only">(opens the original in a new tab)</span>
    </a>
    <template v-else>{{ title }}</template>
  </h3>
</template>
