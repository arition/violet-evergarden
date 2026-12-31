<script setup lang="ts">
import { computed } from 'vue'
import LibraryCardActions from '@/components/library/LibraryCardActions.vue'
import LibraryItemHeading from '@/components/library/LibraryItemHeading.vue'
import LibraryPreviewImage from '@/components/library/LibraryPreviewImage.vue'
import LibraryTierBadge from '@/components/library/LibraryTierBadge.vue'
import SearchSourceLink from '@/components/search/SearchSourceLink.vue'
import { Badge } from '@/components/ui/badge'
import type { StreamPromotion } from '@/composables/useStreamPromotions'
import type { ImageSearchHit, SearchHit } from '@/lib/searchApi'

const props = defineProps<{
  hit: SearchHit
  /** Crops the preview into a fixed box beside the text, as editorial cards do. */
  isEditorial: boolean
  /** This hit's promotion request, if one is running or has failed. */
  promotion: StreamPromotion | undefined
}>()

const emit = defineEmits<{
  /** The owner asked for captures that look like this hit's matched image. */
  findSimilar: []
  /** The owner asked to move this Stream hit to Vault. */
  promote: []
}>()

const similarityFormat = new Intl.NumberFormat(undefined, {
  style: 'percent',
  maximumFractionDigits: 0,
})

function isImageSearchHit(hit: SearchHit): hit is ImageSearchHit {
  return 'matchKind' in hit
}

/** Says how an image hit matched, with the visual similarity when the server measured it. */
const matchLabel = computed(() => {
  if (!isImageSearchHit(props.hit)) return null
  const { matchKind, cosineSimilarity } = props.hit
  if (matchKind === 'Exact') return 'Exact match'
  if (matchKind === 'NearDuplicate') return 'Near duplicate'
  return cosineSimilarity === null
    ? 'Visually similar'
    : `Visually similar · ${similarityFormat.format(cosineSimilarity)}`
})
</script>

<template>
  <article
    class="relative isolate grid overflow-clip rounded-xl border bg-card text-card-foreground"
    :class="isEditorial && hit.preview ? 'sm:grid-cols-[minmax(0,1fr)_8rem]' : ''"
  >
    <div
      v-if="hit.preview"
      :class="
        isEditorial
          ? 'aspect-[4/3] sm:col-start-2 sm:row-start-1 sm:m-4 sm:overflow-clip sm:rounded-lg'
          : ''
      "
    >
      <LibraryPreviewImage :item="hit" :preview="hit.preview" :fill="isEditorial" />
    </div>
    <div class="flex min-w-0 flex-col gap-2 p-3" :class="isEditorial ? 'sm:p-4' : ''">
      <LibraryItemHeading :item="hit" :class="isEditorial ? 'text-base' : 'text-sm'" />
      <div class="flex flex-wrap items-center gap-x-2 gap-y-1 text-xs text-muted-foreground">
        <LibraryTierBadge :tier="hit.tier" />
        <Badge v-if="matchLabel" variant="outline" class="tabular-nums">{{ matchLabel }}</Badge>
        <span v-if="hit.domain" class="min-w-0 truncate" translate="no">{{ hit.domain }}</span>
      </div>
      <SearchSourceLink :hit="hit" />
      <LibraryCardActions
        :item="hit"
        :promotion="promotion"
        @promote="emit('promote')"
        @find-similar="emit('findSimilar')"
      />
    </div>
  </article>
</template>
