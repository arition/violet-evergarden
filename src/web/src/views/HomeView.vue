<script setup lang="ts">
import { CircleAlert, Inbox, PanelLeft } from '@lucide/vue'
import { AnimatePresence, motion } from 'motion-v'
import { useTimeoutFn } from '@vueuse/core'
import { computed, nextTick, onScopeDispose, shallowRef, useId, useTemplateRef, watch } from 'vue'
import { useRoute, useRouter } from 'vue-router'
import LibraryEditorial from '@/components/library/LibraryEditorial.vue'
import LibraryFilterBar from '@/components/library/LibraryFilterBar.vue'
import LibraryGallery from '@/components/library/LibraryGallery.vue'
import LibrarySidebar from '@/components/library/LibrarySidebar.vue'
import SearchResults from '@/components/search/SearchResults.vue'
import WorkspaceSearchBar from '@/components/search/WorkspaceSearchBar.vue'
import WorkspaceHeader from '@/components/WorkspaceHeader.vue'
import { Alert, AlertDescription, AlertTitle } from '@/components/ui/alert'
import { Button } from '@/components/ui/button'
import { Empty, EmptyDescription, EmptyHeader, EmptyMedia, EmptyTitle } from '@/components/ui/empty'
import { Skeleton } from '@/components/ui/skeleton'
import { useLibraryEvents } from '@/composables/useLibraryEvents'
import { useLibraryFeed } from '@/composables/useLibraryFeed'
import { useStreamPromotions } from '@/composables/useStreamPromotions'
import { useWorkspaceSearch } from '@/composables/useWorkspaceSearch'
import { unreachableMessage } from '@/lib/authApi'
import { fetchLibraryFacets } from '@/lib/libraryApi'
import type { LibraryFacets, LibraryItemSummary, LibraryPreview } from '@/lib/libraryApi'
import { describeItemTitle } from '@/lib/libraryItemText'
import { readLibraryView, toLibraryQuery } from '@/lib/libraryView'
import type { LibraryView } from '@/lib/libraryView'
import { layoutSwapMotion } from '@/lib/motion'
import { isAbortError } from '@/lib/ownerApi'
import { confirmOwnerSessionOrEnd } from '@/lib/ownerSession'

/** Live updates that arrive within this window share one refresh. */
const liveRefreshDelayMs = 400

const route = useRoute()
const router = useRouter()

const view = computed(() => readLibraryView(route.query))
const feed = useLibraryFeed(view, () => void confirmOwnerSessionOrEnd(returnToSignIn))
const { items, status, error, isLoadingMore, arrivedIds, nextCursor } = feed

const search = useWorkspaceSearch(view, () => void confirmOwnerSessionOrEnd(returnToSignIn))
const { query: searchQuery } = search
/** The words in the search box, kept when returning to a remembered text search. */
const searchText = shallowRef(searchQuery.value?.kind === 'text' ? searchQuery.value.text : '')
const searchBar = useTemplateRef('searchBar')
const searchResults = useTemplateRef('searchResults')

/** Set when the results heading should take focus as soon as the results appear. */
let isResultsFocusPending = false

/** Finds captures that look like an item's preview and moves focus to the results. */
async function findSimilar(item: LibraryItemSummary & { preview: LibraryPreview | null }) {
  if (item.preview === null) return
  void search.run({ kind: 'similar', item, assetId: item.preview.assetId })
  // The button that started this search may be gone, so focus the results heading instead.
  // Coming from the library, the results mount only after the library fades out.
  await nextTick()
  if (searchResults.value === null) {
    isResultsFocusPending = true
  } else {
    searchResults.value.focusHeading()
  }
}

watch(searchResults, (results) => {
  if (results !== null && isResultsFocusPending) {
    isResultsFocusPending = false
    results.focusHeading()
  }
})

/** Leaves search, empties the box and puts focus back in it. */
function clearSearch() {
  search.clear()
  searchText.value = ''
  searchBar.value?.focusInput()
}

const searchFilterNote = computed(() => {
  if (searchQuery.value?.kind === 'text') {
    return 'Text search covers the whole library. Tier, media, collection and tag filters don’t apply.'
  }
  const scopeNote =
    view.value.collectionId !== null || view.value.tagId !== null
      ? ' Collection and tag filters don’t apply to image search.'
      : ''
  return `${filterSummary.value}.${scopeNote}`
})

const facets = shallowRef<LibraryFacets | null>(null)
const facetsStatus = shallowRef<'loading' | 'ready' | 'error'>('loading')
let facetsController: AbortController | null = null

/** Loads the sidebar's collections and tags, replacing any request still in flight. */
async function loadFacets() {
  facetsController?.abort()
  const controller = new AbortController()
  facetsController = controller
  if (facets.value === null) facetsStatus.value = 'loading'
  try {
    const response = await fetchLibraryFacets(controller.signal)
    if (controller !== facetsController) return
    if (response.status === 200 && response.body !== null) {
      facets.value = response.body
      facetsStatus.value = 'ready'
      return
    }
    if (response.status === 401) void confirmOwnerSessionOrEnd(returnToSignIn)
  } catch (caught) {
    if (isAbortError(caught) || controller !== facetsController) return
  }
  // Keep showing the last good list if a refresh fails.
  if (facets.value === null) facetsStatus.value = 'error'
}

// Coalesces live notices so a burst of captures causes one refresh of items and counts.
const { isPending: isLiveRefreshScheduled, start: startLiveRefresh } = useTimeoutFn(
  () => {
    void feed.refresh()
    void loadFacets()
  },
  liveRefreshDelayMs,
  { immediate: false },
)

/** Schedules one refresh of the loaded range and sidebar counts for a burst of events. */
function scheduleLiveRefresh() {
  if (!isLiveRefreshScheduled.value) {
    startLiveRefresh()
  }
}

const { promotions, promote } = useStreamPromotions(returnToSignIn)
const pageHeading = useTemplateRef('pageHeading')

/** Moves a Stream item to Vault, updates the lists on screen and keeps keyboard focus nearby. */
async function promoteItem(item: LibraryItemSummary) {
  const trigger = document.activeElement
  // Cleared first, so promoting two items with the same title is announced twice.
  announcement.value = ''
  if (!(await promote(item.id))) return

  // The button goes away with the promotion. Move focus only if the owner is still on it.
  const card = document.activeElement === trigger ? (trigger?.closest('li') ?? null) : null
  const neighbor = card?.nextElementSibling ?? card?.previousElementSibling
  feed.markPromoted(item.id)
  search.markPromoted(item.id)
  announcement.value = `Moved ${describeItemTitle(item)} to Vault.`
  scheduleLiveRefresh()
  if (card === null) return
  await nextTick()
  const nextCard = card.isConnected ? card : neighbor?.isConnected ? neighbor : null
  const link = nextCard?.querySelector<HTMLElement>('h3 a')
  if (link) link.focus()
  else if (searchResults.value) searchResults.value.focusHeading()
  else pageHeading.value?.focus()
}

useLibraryEvents({ onChange: scheduleLiveRefresh, onSessionEnded: returnToSignIn })
void loadFacets()
onScopeDispose(() => {
  facetsController?.abort()
})

/** Sends the owner to sign in again once the server has ended the session. */
function returnToSignIn() {
  void router.replace({ name: 'login' })
}

/** Records a new filter or layout in the address bar, which drives everything else. */
function changeView(patch: Partial<LibraryView>) {
  void router.push({ name: 'home', query: toLibraryQuery({ ...view.value, ...patch }) })
}

const scopeName = computed(() => {
  const { collectionId, tagId } = view.value
  if (collectionId !== null) {
    return (
      facets.value?.collections.find((facet) => facet.id === collectionId)?.name ?? 'Collection'
    )
  }
  if (tagId !== null) {
    const name = facets.value?.tags.find((facet) => facet.id === tagId)?.name
    return name === undefined ? 'Tag' : `#${name}`
  }
  return null
})

const filterSummary = computed(() => {
  const { tier, media } = view.value
  const what = media === 'Everything' ? 'Webpages and images' : media
  return tier === 'All' ? `${what} from Vault and Stream` : `${what} in ${tier}`
})

const isSidebarOpen = shallowRef(false)
const sidebarId = useId()

// Close the small-screen panel once a collection or tag has been picked.
watch(
  () => route.fullPath,
  () => {
    isSidebarOpen.value = false
  },
)

// Search results announce their own count, so library updates stay quiet during a search.
const announcement = shallowRef('')
watch([status, searchQuery], ([currentStatus, currentQuery]) => {
  if (currentStatus === 'ready' && currentQuery === null) {
    announcement.value = describeCount(items.value.length, 'shown')
  }
})
watch(arrivedIds, (current, previous) => {
  const added = current.size - previous.size
  if (added > 0 && searchQuery.value === null) {
    announcement.value = describeCount(added, 'just arrived')
  }
})

/** Describes a number of items, such as "1 item shown". */
function describeCount(count: number, suffix: string) {
  return `${count} ${count === 1 ? 'item' : 'items'} ${suffix}`
}

const failureMessage = computed(() =>
  error.value === 'unreachable'
    ? unreachableMessage
    : 'Violet couldn’t load these items. Try again shortly.',
)
</script>

<template>
  <div class="flex min-h-dvh flex-col">
    <a
      href="#library-items"
      class="sr-only rounded-md bg-background px-3 py-2 text-sm font-medium focus:not-sr-only focus:fixed focus:start-3 focus:top-3 focus:z-50 focus:ring-2 focus:ring-ring"
    >
      Skip to items
    </a>
    <WorkspaceHeader />

    <div class="flex flex-1 flex-col lg:grid lg:grid-cols-[16rem_minmax(0,1fr)]">
      <aside
        class="flex flex-col gap-3 border-b bg-sidebar px-3 py-3 lg:border-e lg:border-b-0 lg:py-6"
      >
        <Button
          type="button"
          variant="outline"
          class="self-start lg:hidden"
          :aria-expanded="isSidebarOpen"
          :aria-controls="sidebarId"
          @click="isSidebarOpen = !isSidebarOpen"
        >
          <PanelLeft aria-hidden="true" />
          Collections & Tags
        </Button>
        <div
          :id="sidebarId"
          :class="isSidebarOpen ? 'block' : 'hidden lg:block'"
          class="lg:sticky lg:top-6"
        >
          <LibrarySidebar
            :view="view"
            :facets="facets"
            :status="facetsStatus"
            @retry="loadFacets"
            @collections-changed="loadFacets"
            @session-ended="returnToSignIn"
          />
        </div>
      </aside>

      <main class="flex min-w-0 flex-col gap-6 px-4 py-6 lg:px-8">
        <div class="flex flex-col gap-1">
          <h1
            ref="pageHeading"
            tabindex="-1"
            class="text-2xl font-semibold tracking-tight text-balance outline-none focus-visible:rounded-sm focus-visible:ring-2 focus-visible:ring-ring"
          >
            {{ scopeName ?? 'Library' }}
          </h1>
          <p class="text-sm text-pretty text-muted-foreground">{{ filterSummary }}</p>
        </div>

        <WorkspaceSearchBar
          ref="searchBar"
          v-model:text="searchText"
          @search-text="search.run({ kind: 'text', text: $event })"
          @search-image="search.run({ kind: 'image', image: $event })"
        />

        <LibraryFilterBar :view="view" @change="changeView" />

        <p role="status" class="sr-only">{{ announcement }}</p>

        <div id="library-items" tabindex="-1" class="outline-none">
          <AnimatePresence mode="wait" :initial="false">
            <motion.div v-if="searchQuery !== null" key="search" v-bind="layoutSwapMotion">
              <SearchResults
                ref="searchResults"
                :query="searchQuery"
                :status="search.status.value"
                :hits="search.hits.value"
                :failure="search.failure.value"
                :layout="view.layout"
                :filter-note="searchFilterNote"
                :promotions="promotions"
                @promote="promoteItem"
                @clear="clearSearch"
                @retry="search.retry()"
                @find-similar="findSimilar"
              />
            </motion.div>
            <motion.section
              v-else
              key="library"
              aria-label="Library items"
              class="flex flex-col gap-6"
              v-bind="layoutSwapMotion"
            >
              <div v-if="status === 'loading'" class="flex flex-col gap-3">
                <p class="sr-only">Loading items…</p>
                <div
                  class="grid grid-cols-[repeat(auto-fill,minmax(15rem,1fr))] gap-4"
                  aria-hidden="true"
                >
                  <Skeleton
                    v-for="tile in 8"
                    :key="tile"
                    class="h-48 w-full motion-reduce:animate-none"
                  />
                </div>
              </div>

              <Alert v-else-if="status === 'error'" variant="destructive">
                <CircleAlert aria-hidden="true" />
                <AlertTitle>Items didn’t load</AlertTitle>
                <AlertDescription class="flex flex-col items-start gap-2">
                  <p>{{ failureMessage }}</p>
                  <Button type="button" variant="outline" size="sm" @click="feed.reload()"
                    >Try Again</Button
                  >
                </AlertDescription>
              </Alert>

              <Empty v-else-if="items.length === 0" class="border">
                <EmptyHeader>
                  <EmptyMedia variant="icon">
                    <Inbox aria-hidden="true" />
                  </EmptyMedia>
                  <EmptyTitle><h2>Nothing here yet</h2></EmptyTitle>
                  <EmptyDescription>
                    Captures from the browser extension and Telegram appear here as they arrive. Try
                    another tier, media type, collection or tag.
                  </EmptyDescription>
                </EmptyHeader>
              </Empty>

              <template v-else>
                <AnimatePresence mode="wait" :initial="false">
                  <motion.div :key="view.layout" v-bind="layoutSwapMotion">
                    <LibraryGallery
                      v-if="view.layout === 'gallery'"
                      :items="items"
                      :arrived-ids="arrivedIds"
                      :promotions="promotions"
                      @promote="promoteItem"
                      @find-similar="findSimilar"
                    />
                    <LibraryEditorial
                      v-else
                      :items="items"
                      :arrived-ids="arrivedIds"
                      :promotions="promotions"
                      @promote="promoteItem"
                      @find-similar="findSimilar"
                    />
                  </motion.div>
                </AnimatePresence>

                <div class="flex flex-col items-center gap-2">
                  <Button
                    v-if="nextCursor !== null"
                    type="button"
                    variant="outline"
                    :disabled="isLoadingMore"
                    @click="feed.loadMore()"
                  >
                    {{ isLoadingMore ? 'Loading…' : 'Load More' }}
                  </Button>
                  <p v-else class="text-sm text-muted-foreground">
                    You’ve reached the oldest item.
                  </p>
                  <p v-if="error !== null" role="alert" class="text-sm text-destructive">
                    {{ failureMessage }}
                  </p>
                </div>
              </template>
            </motion.section>
          </AnimatePresence>
        </div>
      </main>
    </div>
  </div>
</template>
