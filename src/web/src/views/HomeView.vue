<script setup lang="ts">
import { CircleAlert, Inbox, PanelLeft, ShieldCheck } from '@lucide/vue'
import { AnimatePresence, motion } from 'motion-v'
import { useTimeoutFn } from '@vueuse/core'
import { computed, onScopeDispose, shallowRef, useId, watch } from 'vue'
import { RouterLink, useRoute, useRouter } from 'vue-router'
import LibraryEditorial from '@/components/library/LibraryEditorial.vue'
import LibraryFilterBar from '@/components/library/LibraryFilterBar.vue'
import LibraryGallery from '@/components/library/LibraryGallery.vue'
import LibrarySidebar from '@/components/library/LibrarySidebar.vue'
import SignOutButton from '@/components/SignOutButton.vue'
import { Alert, AlertDescription, AlertTitle } from '@/components/ui/alert'
import { Button } from '@/components/ui/button'
import { Empty, EmptyDescription, EmptyHeader, EmptyMedia, EmptyTitle } from '@/components/ui/empty'
import { Skeleton } from '@/components/ui/skeleton'
import { useLibraryEvents } from '@/composables/useLibraryEvents'
import { useLibraryFeed } from '@/composables/useLibraryFeed'
import { unreachableMessage } from '@/lib/authApi'
import { fetchLibraryFacets } from '@/lib/libraryApi'
import type { LibraryFacets } from '@/lib/libraryApi'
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

/** Schedules a coalesced refresh of the first page and sidebar counts if none is pending. */
function scheduleLiveRefresh() {
  if (!isLiveRefreshScheduled.value) {
    startLiveRefresh()
  }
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

const announcement = shallowRef('')
watch(status, (current) => {
  if (current === 'ready') announcement.value = describeCount(items.value.length, 'shown')
})
watch(arrivedIds, (current, previous) => {
  const added = current.size - previous.size
  if (added > 0) announcement.value = describeCount(added, 'just arrived')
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
    <header class="flex flex-wrap items-center gap-3 border-b px-4 py-3 lg:px-6">
      <p class="font-semibold tracking-tight" translate="no">Violet Evergarden</p>
      <nav aria-label="Account" class="ms-auto flex flex-wrap items-center gap-2">
        <Button as-child variant="ghost">
          <RouterLink :to="{ name: 'security' }">
            <ShieldCheck aria-hidden="true" />
            Sign-in security
          </RouterLink>
        </Button>
        <SignOutButton />
      </nav>
    </header>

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
          />
        </div>
      </aside>

      <main class="flex min-w-0 flex-col gap-6 px-4 py-6 lg:px-8">
        <div class="flex flex-col gap-1">
          <h1
            tabindex="-1"
            class="text-2xl font-semibold tracking-tight text-balance outline-none focus-visible:rounded-sm focus-visible:ring-2 focus-visible:ring-ring"
          >
            {{ scopeName ?? 'Library' }}
          </h1>
          <p class="text-sm text-pretty text-muted-foreground">{{ filterSummary }}</p>
        </div>

        <LibraryFilterBar :view="view" @change="changeView" />

        <p role="status" class="sr-only">{{ announcement }}</p>

        <section id="library-items" tabindex="-1" class="flex flex-col gap-6 outline-none">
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
                />
                <LibraryEditorial v-else :items="items" :arrived-ids="arrivedIds" />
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
              <p v-else class="text-sm text-muted-foreground">You’ve reached the oldest item.</p>
              <p v-if="error !== null" role="alert" class="text-sm text-destructive">
                {{ failureMessage }}
              </p>
            </div>
          </template>
        </section>
      </main>
    </div>
  </div>
</template>
