<script setup lang="ts">
import { ArrowLeft, CircleAlert, ExternalLink, FileQuestionMark } from '@lucide/vue'
import { computed, onScopeDispose, shallowRef, watch } from 'vue'
import { RouterLink, useRoute, useRouter } from 'vue-router'
import LibraryItemMeta from '@/components/library/LibraryItemMeta.vue'
import LibraryPreviewImage from '@/components/library/LibraryPreviewImage.vue'
import WorkspaceHeader from '@/components/WorkspaceHeader.vue'
import { Alert, AlertDescription, AlertTitle } from '@/components/ui/alert'
import { Button } from '@/components/ui/button'
import { Empty, EmptyDescription, EmptyHeader, EmptyMedia, EmptyTitle } from '@/components/ui/empty'
import { Skeleton } from '@/components/ui/skeleton'
import { unreachableMessage } from '@/lib/authApi'
import { toExternalHref } from '@/lib/externalLink'
import { fetchLibraryItem } from '@/lib/libraryApi'
import type { LibraryItem } from '@/lib/libraryApi'
import { describeItemTitle } from '@/lib/libraryItemText'
import { readLibraryReturnPath } from '@/lib/libraryView'
import { isAbortError } from '@/lib/ownerApi'
import { confirmOwnerSessionOrEnd } from '@/lib/ownerSession'

const route = useRoute()
const router = useRouter()

const itemId = computed(() => String(route.params.id))
const item = shallowRef<LibraryItem | null>(null)
const status = shallowRef<'loading' | 'ready' | 'missing' | 'error'>('loading')
const failureMessage = shallowRef('')
/** Where "Back to Library" goes: the last library view in this tab, with its filters. */
const backTarget = computed(() => readLibraryReturnPath())
let controller: AbortController | null = null

/** Loads the item in the address bar, replacing any request for an earlier one. */
async function load() {
  controller?.abort()
  const current = new AbortController()
  controller = current
  item.value = null
  status.value = 'loading'
  document.title = 'Item · Violet Evergarden'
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
      status.value = 'missing'
      return
    }
    if (response.status === 401) void confirmOwnerSessionOrEnd(returnToSignIn)
    failureMessage.value = 'Violet couldn’t load this item. Try again shortly.'
  } catch (caught) {
    if (isAbortError(caught) || current !== controller) return
    failureMessage.value = unreachableMessage
  }
  status.value = 'error'
}

/** Sends the owner to sign in again and brings them back to this item afterwards. */
function returnToSignIn() {
  void router.replace({ name: 'login', query: { next: route.path } })
}

// The same page stays mounted when only the ID changes, so load on every change.
watch(itemId, () => void load(), { immediate: true })
onScopeDispose(() => controller?.abort())

const title = computed(() => (item.value === null ? 'Item' : describeItemTitle(item.value)))
const originalHref = computed(() => toExternalHref(item.value?.canonicalUrl ?? null))
</script>

<template>
  <!-- One capture's title, details, preview, excerpt and original link. Search hits link here for their source page. -->
  <div class="flex min-h-dvh flex-col">
    <WorkspaceHeader />
    <main class="mx-auto flex w-full max-w-3xl min-w-0 flex-col gap-6 px-4 py-6 lg:px-8">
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
          <Button type="button" variant="outline" size="sm" @click="load">Try Again</Button>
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

      <article v-else-if="item" class="flex flex-col gap-4">
        <LibraryItemMeta :item="item" />
        <div v-if="item.preview" class="overflow-clip rounded-xl border">
          <LibraryPreviewImage :item="item" :preview="item.preview" />
        </div>
        <p v-if="item.excerpt" class="text-pretty break-words text-muted-foreground">
          {{ item.excerpt }}
        </p>
        <Button v-if="originalHref" as-child variant="outline" class="self-start">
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
      </article>
    </main>
  </div>
</template>
