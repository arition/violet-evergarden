<script setup lang="ts">
import { CircleAlert, SearchX, X } from '@lucide/vue'
import { useObjectUrl } from '@vueuse/core'
import { computed, shallowRef, useId, useTemplateRef, watch } from 'vue'
import SearchHitCard from '@/components/search/SearchHitCard.vue'
import { Alert, AlertDescription, AlertTitle } from '@/components/ui/alert'
import { Button } from '@/components/ui/button'
import { Empty, EmptyDescription, EmptyHeader, EmptyMedia, EmptyTitle } from '@/components/ui/empty'
import { Skeleton } from '@/components/ui/skeleton'
import type { StreamPromotion } from '@/composables/useStreamPromotions'
import type { WorkspaceSearchQuery, WorkspaceSearchStatus } from '@/composables/useWorkspaceSearch'
import { describeItemTitle } from '@/lib/libraryItemText'
import type { LibraryLayout } from '@/lib/libraryView'
import type { SearchHit } from '@/lib/searchApi'

const props = defineProps<{
  query: WorkspaceSearchQuery
  status: WorkspaceSearchStatus
  hits: SearchHit[]
  failure: string | null
  layout: LibraryLayout
  /** Which filters the results honor, since text and image search differ. */
  filterNote: string
  /** Promotion requests that are running or have failed, by item ID. */
  promotions: ReadonlyMap<string, StreamPromotion>
}>()

const emit = defineEmits<{
  clear: []
  retry: []
  findSimilar: [hit: SearchHit]
  /** The owner asked to move this Stream hit to Vault. */
  promote: [hit: SearchHit]
}>()

const heading = computed(() => {
  const { query } = props
  if (query.kind === 'text') return `Results for “${query.text}”`
  if (query.kind === 'image') return 'Matches for your image'
  return `Similar to ${describeItemTitle(query.item)}`
})

// The pasted or dropped image stays in memory; this URL only previews it and is revoked on change.
const queryImageUrl = useObjectUrl(() => (props.query.kind === 'image' ? props.query.image : null))
const hasQueryImageFailed = shallowRef(false)
watch(queryImageUrl, () => {
  hasQueryImageFailed.value = false
})

const announcement = computed(() => {
  if (props.status === 'loading') return 'Searching…'
  if (props.status === 'error') return ''
  const count = props.hits.length
  return count === 0 ? 'No matches' : `${count} ${count === 1 ? 'match' : 'matches'}`
})

const headingId = useId()
const headingElement = useTemplateRef('headingElement')

defineExpose({
  /** Moves focus to the results heading, for searches started from a control that disappears. */
  focusHeading: () => headingElement.value?.focus(),
})
</script>

<template>
  <section :aria-labelledby="headingId" class="flex flex-col gap-4">
    <div class="flex flex-wrap items-start gap-3">
      <img
        v-if="queryImageUrl && !hasQueryImageFailed"
        :src="queryImageUrl"
        alt="Your search image"
        width="64"
        height="64"
        class="size-16 shrink-0 rounded-lg border bg-muted object-cover"
        @error="hasQueryImageFailed = true"
      />
      <div class="flex min-w-0 flex-1 flex-col gap-1">
        <h2
          :id="headingId"
          ref="headingElement"
          tabindex="-1"
          class="text-lg font-semibold tracking-tight text-pretty break-words outline-none focus-visible:rounded-sm focus-visible:ring-2 focus-visible:ring-ring"
        >
          {{ heading }}
        </h2>
        <p class="text-sm text-pretty text-muted-foreground">{{ filterNote }}</p>
      </div>
      <Button type="button" variant="outline" @click="emit('clear')">
        <X aria-hidden="true" />
        Clear Search
      </Button>
    </div>

    <p role="status" class="sr-only">{{ announcement }}</p>

    <div
      v-if="status === 'loading'"
      class="grid grid-cols-[repeat(auto-fill,minmax(15rem,1fr))] gap-4"
      aria-hidden="true"
    >
      <Skeleton v-for="tile in 6" :key="tile" class="h-48 w-full motion-reduce:animate-none" />
    </div>

    <Alert v-else-if="status === 'error'" variant="destructive">
      <CircleAlert aria-hidden="true" />
      <AlertTitle>Search didn’t finish</AlertTitle>
      <AlertDescription class="flex flex-col items-start gap-2">
        <p>{{ failure }}</p>
        <Button type="button" variant="outline" size="sm" @click="emit('retry')">Try Again</Button>
      </AlertDescription>
    </Alert>

    <Empty v-else-if="hits.length === 0" class="border">
      <EmptyHeader>
        <EmptyMedia variant="icon">
          <SearchX aria-hidden="true" />
        </EmptyMedia>
        <EmptyTitle><h3>No matches</h3></EmptyTitle>
        <EmptyDescription>
          Try other words, another image, or a wider tier and media filter. New captures become
          searchable by image once Violet has indexed them.
        </EmptyDescription>
      </EmptyHeader>
    </Empty>

    <ul
      v-else
      aria-label="Search results"
      :class="
        layout === 'gallery'
          ? 'columns-[15rem] gap-4'
          : 'mx-auto flex w-full max-w-3xl flex-col gap-3'
      "
    >
      <li
        v-for="hit in hits"
        :key="hit.id"
        :class="layout === 'gallery' ? 'break-inside-avoid pb-4' : ''"
      >
        <SearchHitCard
          :hit="hit"
          :is-editorial="layout === 'editorial'"
          :promotion="promotions.get(hit.id)"
          @promote="emit('promote', hit)"
          @find-similar="emit('findSimilar', hit)"
        />
      </li>
    </ul>
  </section>
</template>
