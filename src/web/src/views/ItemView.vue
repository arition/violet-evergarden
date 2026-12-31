<script setup lang="ts">
import {
  Archive,
  ArrowLeft,
  BookOpenText,
  CircleAlert,
  ExternalLink,
  FileCode,
  FileQuestionMark,
  Image as ImageIcon,
  Star,
} from '@lucide/vue'
import { computed, nextTick, onScopeDispose, shallowRef, useId, useTemplateRef, watch } from 'vue'
import { RouterLink, useRoute, useRouter } from 'vue-router'
import ItemCollections from '@/components/item/ItemCollections.vue'
import ItemNotes from '@/components/item/ItemNotes.vue'
import ItemTags from '@/components/item/ItemTags.vue'
import MarkdownReader from '@/components/item/MarkdownReader.vue'
import ScreenshotViewer from '@/components/item/ScreenshotViewer.vue'
import SnapshotFrame from '@/components/item/SnapshotFrame.vue'
import LibraryItemMeta from '@/components/library/LibraryItemMeta.vue'
import LibraryPreviewImage from '@/components/library/LibraryPreviewImage.vue'
import WorkspaceHeader from '@/components/WorkspaceHeader.vue'
import { Alert, AlertDescription, AlertTitle } from '@/components/ui/alert'
import { Button } from '@/components/ui/button'
import { Empty, EmptyDescription, EmptyHeader, EmptyMedia, EmptyTitle } from '@/components/ui/empty'
import { Skeleton } from '@/components/ui/skeleton'
import { Tabs, TabsContent, TabsList, TabsTrigger } from '@/components/ui/tabs'
import { describeAuthFailure, unreachableMessage } from '@/lib/authApi'
import { promoteToVault, setFavorite } from '@/lib/curationApi'
import { toExternalHref } from '@/lib/externalLink'
import { fetchLibraryItem } from '@/lib/libraryApi'
import type { LibraryItemDetail } from '@/lib/libraryApi'
import { describeItemTitle } from '@/lib/libraryItemText'
import { readLibraryReturnPath } from '@/lib/libraryView'
import { isAbortError } from '@/lib/ownerApi'
import { confirmOwnerSessionOrEnd, describeOwnerFailure } from '@/lib/ownerSession'

/** The ways a captured webpage can be viewed, in tab order. */
type ItemViewMode = 'reader' | 'snapshot' | 'screenshot'

const route = useRoute()
const router = useRouter()

const itemId = computed(() => String(route.params.id))
const item = shallowRef<LibraryItemDetail | null>(null)
const status = shallowRef<'loading' | 'ready' | 'missing' | 'error'>('loading')
const failureMessage = shallowRef('')
const isUpdatingFavorite = shallowRef(false)
const favoriteError = shallowRef('')
const isPromoting = shallowRef(false)
const promotionMessage = shallowRef('')
const promotionError = shallowRef('')
const promotionNotice = useTemplateRef<HTMLParagraphElement>('promotionNotice')
const readerHeadingId = useId()
/** Where "Back to Library" goes: the last library view in this tab, with its filters. */
const backTarget = computed(() => readLibraryReturnPath())
let controller: AbortController | null = null

/**
 * Loads the item in the address bar, replacing any request for an earlier one. A quiet reload,
 * after the owner changed the item, keeps the page on screen instead of showing placeholders.
 */
async function load(options: { quiet?: boolean } = {}) {
  controller?.abort()
  const current = new AbortController()
  controller = current
  if (!options.quiet) {
    item.value = null
    status.value = 'loading'
    promotionMessage.value = ''
    promotionError.value = ''
    favoriteError.value = ''
    document.title = 'Item · Violet Evergarden'
  }
  try {
    const response = await fetchLibraryItem(itemId.value, current.signal)
    if (current !== controller) return
    if (response.status === 200 && response.body !== null) {
      item.value = response.body
      status.value = 'ready'
      document.title = `${describeItemTitle(response.body)} · Violet Evergarden`
      return
    }
    if (response.status === 404) {
      item.value = null
      status.value = 'missing'
      return
    }
    if (response.status === 401) void confirmOwnerSessionOrEnd(returnToSignIn)
    if (options.quiet) return
    failureMessage.value = 'Violet couldn’t load this item. Try again shortly.'
  } catch (caught) {
    if (isAbortError(caught) || current !== controller || options.quiet) return
    failureMessage.value = unreachableMessage
  }
  status.value = 'error'
}

/** Sends the owner to sign in again and brings them back to this item afterwards. */
function returnToSignIn() {
  void router.replace({ name: 'login', query: { next: route.path } })
}

/** Change expiry protection without moving the item between Stream and Vault. */
async function toggleFavorite() {
  const current = item.value
  if (!current || isUpdatingFavorite.value) return
  isUpdatingFavorite.value = true
  favoriteError.value = ''
  try {
    const isFavorite = !current.isFavorite
    const response = await setFavorite(current.id, isFavorite)
    if (current.id !== item.value?.id) return
    if (response.status === 204) {
      item.value = { ...item.value, isFavorite }
      // Supersede any older read started by a concurrent notes, tag or collection change.
      await load({ quiet: true })
    } else if (response.status === 404) {
      status.value = 'missing'
      item.value = null
    } else {
      favoriteError.value = (await describeOwnerFailure(response, returnToSignIn)) ?? ''
    }
  } catch {
    if (current.id === item.value?.id) favoriteError.value = unreachableMessage
  } finally {
    isUpdatingFavorite.value = false
  }
}

/** Moves a Stream capture to Vault, then reads it again to show its new tier and expiry. */
async function promote() {
  if (isPromoting.value || item.value === null) return
  isPromoting.value = true
  promotionMessage.value = ''
  promotionError.value = ''
  try {
    const response = await promoteToVault(item.value.id)
    if (response.status === 204) {
      await load({ quiet: true })
      promotionMessage.value = 'Moved to Vault. Violet will keep it until you delete it.'
      // The button is gone now, so focus moves to the confirmation in its place.
      await nextTick()
      promotionNotice.value?.focus()
    } else if (response.status === 404) {
      status.value = 'missing'
      item.value = null
    } else if (response.status === 401) {
      if (await confirmOwnerSessionOrEnd(returnToSignIn)) {
        promotionError.value = 'Violet couldn’t move this item. Try again.'
      }
    } else {
      promotionError.value = describeAuthFailure(response)
    }
  } catch {
    promotionError.value = unreachableMessage
  } finally {
    isPromoting.value = false
  }
}

// The same page stays mounted when only the ID changes, so load on every change.
watch(itemId, () => void load(), { immediate: true })
onScopeDispose(() => controller?.abort())

const title = computed(() => (item.value === null ? 'Item' : describeItemTitle(item.value)))
const originalHref = computed(() => toExternalHref(item.value?.canonicalUrl ?? null))
const readerMarkdown = computed(() =>
  item.value?.readableMarkdown?.trim() ? item.value.readableMarkdown : null,
)

/** Views offered for this item. Image captures have none beyond their preview. */
const viewModes = computed<ItemViewMode[]>(() => {
  const current = item.value
  if (current === null || current.kind !== 'Webpage') return []
  const modes: ItemViewMode[] = ['reader']
  if (current.hasHtmlSnapshot) modes.push('snapshot')
  if (current.hasVisualSnapshot) modes.push('screenshot')
  return modes
})
</script>

<template>
  <!-- One capture: its details, preview, reader text, archived snapshot and screenshot, tier, tags and collections. Search hits link here for their source page. -->
  <div class="flex min-h-dvh flex-col">
    <WorkspaceHeader />
    <main class="mx-auto flex w-full max-w-4xl min-w-0 flex-col gap-6 px-4 py-6 lg:px-8">
      <RouterLink
        :to="backTarget"
        class="inline-flex items-center gap-1.5 self-start rounded-sm text-sm font-medium text-muted-foreground hover:text-foreground focus-visible:ring-2 focus-visible:ring-ring focus-visible:outline-none"
      >
        <ArrowLeft aria-hidden="true" class="size-4" />
        Back to Library
      </RouterLink>

      <h1
        tabindex="-1"
        class="text-2xl font-semibold tracking-tight text-balance break-words outline-none focus-visible:rounded-sm focus-visible:ring-2 focus-visible:ring-ring"
      >
        {{ title }}
      </h1>

      <div v-if="status === 'loading'" class="flex flex-col gap-3">
        <p role="status" class="sr-only">Loading item…</p>
        <Skeleton class="h-4 w-1/3 motion-reduce:animate-none" aria-hidden="true" />
        <Skeleton class="h-64 w-full motion-reduce:animate-none" aria-hidden="true" />
      </div>

      <Alert v-else-if="status === 'error'" variant="destructive">
        <CircleAlert aria-hidden="true" />
        <AlertTitle>Item didn’t load</AlertTitle>
        <AlertDescription class="flex flex-col items-start gap-2">
          <p>{{ failureMessage }}</p>
          <Button type="button" variant="outline" size="sm" @click="load()">Try Again</Button>
        </AlertDescription>
      </Alert>

      <Empty v-else-if="status === 'missing'" class="border">
        <EmptyHeader>
          <EmptyMedia variant="icon">
            <FileQuestionMark aria-hidden="true" />
          </EmptyMedia>
          <EmptyTitle><h2>This item isn’t in the library</h2></EmptyTitle>
          <EmptyDescription>
            It may have expired from Stream or been removed. Search again to find related captures.
          </EmptyDescription>
        </EmptyHeader>
      </Empty>

      <article v-else-if="item" :key="item.id" class="flex flex-col gap-8">
        <div class="flex flex-col gap-4">
          <LibraryItemMeta :item="item" />
          <div class="flex flex-wrap items-center gap-2">
            <Button
              v-if="item.tier === 'Stream'"
              type="button"
              :disabled="isPromoting"
              @click="promote"
            >
              <Archive aria-hidden="true" />
              {{ isPromoting ? 'Promoting…' : 'Promote to Vault' }}
            </Button>
            <Button
              type="button"
              variant="outline"
              :aria-pressed="item.isFavorite"
              :disabled="isUpdatingFavorite"
              @click="toggleFavorite"
            >
              <Star aria-hidden="true" :class="{ 'fill-current': item.isFavorite }" />
              Favorite
            </Button>
            <Button v-if="originalHref" as-child variant="outline">
              <a
                :href="originalHref"
                target="_blank"
                rel="noopener noreferrer"
                referrerpolicy="no-referrer"
              >
                <ExternalLink aria-hidden="true" />
                Open Original
                <span class="sr-only">(opens in a new tab)</span>
              </a>
            </Button>
          </div>
          <p v-if="favoriteError" role="alert" class="text-sm text-destructive">
            {{ favoriteError }}
          </p>
          <p
            v-if="promotionMessage"
            ref="promotionNotice"
            tabindex="-1"
            class="text-sm outline-none focus-visible:rounded-sm focus-visible:ring-2 focus-visible:ring-ring"
          >
            {{ promotionMessage }}
          </p>
          <p v-if="promotionError" role="alert" class="text-sm text-destructive">
            {{ promotionError }}
          </p>
        </div>

        <div v-if="item.preview" class="overflow-clip rounded-xl border">
          <LibraryPreviewImage :item="item" :preview="item.preview" />
        </div>
        <p
          v-if="item.excerpt && !readerMarkdown"
          class="text-pretty break-words text-muted-foreground"
        >
          {{ item.excerpt }}
        </p>

        <!-- Opening the snapshot asks the server for a signed link, so tabs open on activation, not on arrow-key focus. -->
        <Tabs
          v-if="viewModes.length > 1"
          default-value="reader"
          activation-mode="manual"
          class="gap-4"
        >
          <TabsList aria-label="How to view this page" class="max-w-full overflow-x-auto">
            <TabsTrigger value="reader" class="flex-none px-3">
              <BookOpenText aria-hidden="true" />
              Reader
            </TabsTrigger>
            <TabsTrigger v-if="item.hasHtmlSnapshot" value="snapshot" class="flex-none px-3">
              <FileCode aria-hidden="true" />
              Snapshot
            </TabsTrigger>
            <TabsTrigger v-if="item.hasVisualSnapshot" value="screenshot" class="flex-none px-3">
              <ImageIcon aria-hidden="true" />
              Screenshot
            </TabsTrigger>
          </TabsList>
          <TabsContent value="reader" class="text-base">
            <MarkdownReader v-if="readerMarkdown" :markdown="readerMarkdown" />
            <p v-else class="text-muted-foreground">
              Violet didn’t extract readable text from this page.
            </p>
          </TabsContent>
          <TabsContent v-if="item.hasHtmlSnapshot" value="snapshot">
            <SnapshotFrame :item-id="item.id" :title="title" @session-ended="returnToSignIn" />
          </TabsContent>
          <TabsContent v-if="item.hasVisualSnapshot" value="screenshot">
            <ScreenshotViewer :item-id="item.id" :title="title" />
          </TabsContent>
        </Tabs>
        <section
          v-else-if="viewModes.length === 1 && readerMarkdown"
          :aria-labelledby="readerHeadingId"
          class="flex flex-col gap-4"
        >
          <h2 :id="readerHeadingId" class="text-lg font-semibold">Reader</h2>
          <MarkdownReader :markdown="readerMarkdown" />
        </section>

        <ItemTags
          :item-id="item.id"
          :tags="item.tags"
          @changed="load({ quiet: true })"
          @session-ended="returnToSignIn"
        />

        <ItemNotes
          :item-id="item.id"
          :notes="item.notes ?? ''"
          @changed="load({ quiet: true })"
          @session-ended="returnToSignIn"
        />

        <ItemCollections
          :item-id="item.id"
          :collections="item.collections"
          @changed="load({ quiet: true })"
          @session-ended="returnToSignIn"
        />
      </article>
    </main>
  </div>
</template>
