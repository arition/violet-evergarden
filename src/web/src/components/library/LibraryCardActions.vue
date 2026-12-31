<script setup lang="ts">
import { Archive } from '@lucide/vue'
import { computed, useId } from 'vue'
import OpenOriginalLink from '@/components/library/OpenOriginalLink.vue'
import FindSimilarButton from '@/components/search/FindSimilarButton.vue'
import { Button } from '@/components/ui/button'
import type { StreamPromotion } from '@/composables/useStreamPromotions'
import { toExternalHref } from '@/lib/externalLink'
import type { LibraryItemSummary, LibraryPreview } from '@/lib/libraryApi'
import { describeItemTitle } from '@/lib/libraryItemText'

const props = defineProps<{
  item: LibraryItemSummary & { preview: LibraryPreview | null }
  /** This item's promotion request, if one is running or has failed. */
  promotion: StreamPromotion | undefined
}>()

const emit = defineEmits<{
  /** The owner asked to move this Stream item to Vault. */
  promote: []
  /** The owner asked for captures that look like this item's preview image. */
  findSimilar: []
}>()

const title = computed(() => describeItemTitle(props.item))
const hasActions = computed(
  () =>
    props.item.tier === 'Stream' ||
    props.item.preview !== null ||
    toExternalHref(props.item.canonicalUrl) !== null,
)
const errorId = useId()

/** Emits a promotion request unless one is already running for this card. */
function requestPromote() {
  if (!props.promotion?.isPending) emit('promote')
}
</script>

<template>
  <div v-if="hasActions" class="flex flex-col gap-2">
    <!-- The heading's link covers the whole card, so each control is raised above it. -->
    <div class="flex flex-wrap items-center gap-2 *:relative *:z-10">
      <!-- aria-disabled keeps keyboard focus on the button while the request runs. -->
      <Button
        v-if="item.tier === 'Stream'"
        type="button"
        size="sm"
        class="aria-disabled:opacity-50"
        :aria-disabled="promotion?.isPending ? 'true' : undefined"
        :aria-describedby="promotion?.error ? errorId : undefined"
        @click="requestPromote"
      >
        <Archive aria-hidden="true" />
        {{ promotion?.isPending ? 'Promoting…' : 'Promote to Vault'
        }}<span class="sr-only"> for {{ title }}</span>
      </Button>
      <OpenOriginalLink :item="item" size="sm" />
      <FindSimilarButton v-if="item.preview" :item="item" @find-similar="emit('findSimilar')" />
    </div>
    <p
      v-if="item.tier === 'Stream' && promotion?.error"
      :id="errorId"
      role="alert"
      class="text-sm text-pretty text-destructive"
    >
      {{ promotion.error }}
    </p>
  </div>
</template>
