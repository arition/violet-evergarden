<script setup lang="ts">
import { ExternalLink } from '@lucide/vue'
import { computed } from 'vue'
import { Button } from '@/components/ui/button'
import type { ButtonVariants } from '@/components/ui/button'
import { toExternalHref } from '@/lib/externalLink'
import type { LibraryItemSummary } from '@/lib/libraryApi'
import { describeItemTitle } from '@/lib/libraryItemText'

const props = defineProps<{
  item: LibraryItemSummary
  size?: ButtonVariants['size']
}>()

const href = computed(() => toExternalHref(props.item.canonicalUrl))
const title = computed(() => describeItemTitle(props.item))
</script>

<template>
  <!-- Opens the captured original in a new tab. Renders nothing when its URL is not http(s). -->
  <Button v-if="href" as-child variant="outline" :size="size">
    <a :href="href" target="_blank" rel="noopener noreferrer" referrerpolicy="no-referrer">
      <ExternalLink aria-hidden="true" />
      Open Original<span class="sr-only"> of {{ title }} (opens in a new tab)</span>
    </a>
  </Button>
</template>
