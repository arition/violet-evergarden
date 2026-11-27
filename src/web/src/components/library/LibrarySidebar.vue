<script setup lang="ts">
import { Ellipsis, Folder, Hash, LibraryBig, Pencil, Plus, Trash } from '@lucide/vue'
import { motion } from 'motion-v'
import { computed, onMounted, shallowRef, useId, useTemplateRef, watch } from 'vue'
import { RouterLink, useRouter } from 'vue-router'
import type { RouteLocationRaw } from 'vue-router'
import CollectionNameDialog from '@/components/library/CollectionNameDialog.vue'
import {
  AlertDialog,
  AlertDialogCancel,
  AlertDialogContent,
  AlertDialogDescription,
  AlertDialogFooter,
  AlertDialogHeader,
  AlertDialogTitle,
} from '@/components/ui/alert-dialog'
import { Button } from '@/components/ui/button'
import {
  DropdownMenu,
  DropdownMenuContent,
  DropdownMenuItem,
  DropdownMenuSeparator,
  DropdownMenuTrigger,
} from '@/components/ui/dropdown-menu'
import { Skeleton } from '@/components/ui/skeleton'
import { unreachableMessage } from '@/lib/authApi'
import { createCollection, deleteCollection, renameCollection } from '@/lib/curationApi'
import type { LibraryFacet, LibraryFacets } from '@/lib/libraryApi'
import { toLibraryQuery } from '@/lib/libraryView'
import type { LibraryView } from '@/lib/libraryView'
import { arrivalChipMotion } from '@/lib/motion'
import { describeOwnerFailure } from '@/lib/ownerSession'

const props = defineProps<{
  view: LibraryView
  facets: LibraryFacets | null
  status: 'loading' | 'ready' | 'error'
}>()

const emit = defineEmits<{
  retry: []
  /** A collection was created, renamed or deleted; the parent should reload the facets. */
  collectionsChanged: []
  /** The browser session ended; the parent should send the owner to sign in. */
  sessionEnded: []
}>()

const router = useRouter()
const collectionsHeadingId = useId()
const tagsHeadingId = useId()
const collectionsHeading = useTemplateRef<HTMLHeadingElement>('collectionsHeading')
const statusMessage = shallowRef('')

/** Keeps the tier, media and layout, and switches only the collection or tag. */
function buildScopeRoute(scope: Pick<LibraryView, 'collectionId' | 'tagId'>): RouteLocationRaw {
  return { name: 'home', query: toLibraryQuery({ ...props.view, ...scope }) }
}

/**
 * Collections in the first list shown appear at once; ones created later fade in. The flag flips
 * after that first list has rendered.
 */
const isFirstListShown = shallowRef(false)
/** Flips the flag once a list is on screen. Runs after rendering so that list itself stays still. */
function markFirstListShown() {
  if (props.facets !== null) isFirstListShown.value = true
}
onMounted(markFirstListShown)
watch(() => props.facets !== null, markFirstListShown, { flush: 'post' })

/** What the name dialog is for: a new collection, or renaming an existing one. */
type NameDialogTarget = { kind: 'create' } | { kind: 'rename'; collection: LibraryFacet }

const nameDialogTarget = shallowRef<NameDialogTarget>({ kind: 'create' })
const isNameDialogOpen = shallowRef(false)

const nameDialog = computed(() => {
  const target = nameDialogTarget.value
  if (target.kind === 'create') {
    return {
      title: 'New collection',
      description: 'Collections group items without copying them. An item can be in several.',
      submitLabel: 'Create Collection',
      initialName: '',
      save: (name: string) => createCollection(name),
    }
  }
  return {
    title: `Rename ${target.collection.name}`,
    description: 'Its items stay in it under the new name.',
    submitLabel: 'Rename Collection',
    initialName: target.collection.name,
    save: (name: string) => renameCollection(target.collection.id, name),
  }
})

/** Opens the name dialog for a new or an existing collection. */
function openNameDialog(target: NameDialogTarget) {
  statusMessage.value = ''
  nameDialogTarget.value = target
  isNameDialogOpen.value = true
}

/** Announces a saved name and asks the parent for the updated list. */
function onNameSaved(name: string, isGone: boolean) {
  if (isGone) {
    statusMessage.value = 'That collection was already deleted.'
  } else {
    statusMessage.value =
      nameDialogTarget.value.kind === 'create'
        ? `Created collection ${name}.`
        : `Renamed collection to ${name}.`
  }
  emit('collectionsChanged')
}

/** The collection the delete confirmation is about, kept while the dialog closes. */
const pendingDelete = shallowRef<LibraryFacet | null>(null)
const isDeleteOpen = shallowRef(false)
const isDeleting = shallowRef(false)
const deleteError = shallowRef('')
/** Set when a deletion removed the row whose menu opened the dialog. */
let isDeletedRowGone = false

/** Opens the confirmation for one collection. */
function askToDelete(collection: LibraryFacet) {
  statusMessage.value = ''
  pendingDelete.value = collection
  deleteError.value = ''
  isDeleteOpen.value = true
}

/**
 * Deletes the collection in the dialog. Its items stay in the library. When the library was
 * showing that collection, it goes back to all items with the same tier and media.
 */
async function confirmDelete() {
  const collection = pendingDelete.value
  if (collection === null || isDeleting.value) return
  isDeleting.value = true
  deleteError.value = ''
  try {
    const response = await deleteCollection(collection.id)
    if (response.status === 204 || response.status === 404) {
      statusMessage.value = `Deleted collection ${collection.name}. Its items are still in the library.`
      isDeletedRowGone = true
      isDeleteOpen.value = false
      if (props.view.collectionId === collection.id) {
        void router.replace(buildScopeRoute({ collectionId: null, tagId: null }))
      }
      emit('collectionsChanged')
      return
    }
    const message = await describeOwnerFailure(response, () => emit('sessionEnded'))
    if (message === null) {
      isDeleteOpen.value = false
      return
    }
    deleteError.value = message
  } catch {
    deleteError.value = unreachableMessage
  } finally {
    isDeleting.value = false
  }
}

/** The menu that opened the dialog goes away with its row, so focus moves to the section heading. */
function onDeleteCloseFocus(event: Event) {
  if (!isDeletedRowGone) return
  isDeletedRowGone = false
  event.preventDefault()
  collectionsHeading.value?.focus()
}

const linkClass =
  'flex min-h-8 items-center gap-2 rounded-md px-2 py-1.5 text-sm text-sidebar-foreground hover:bg-sidebar-accent hover:text-sidebar-accent-foreground focus-visible:ring-2 focus-visible:ring-sidebar-ring focus-visible:outline-none aria-[current=page]:bg-sidebar-accent aria-[current=page]:font-medium aria-[current=page]:text-sidebar-accent-foreground'
const headingClass =
  'px-2 text-xs font-medium text-muted-foreground outline-none focus-visible:rounded-sm focus-visible:ring-2 focus-visible:ring-sidebar-ring'
</script>

<template>
  <nav aria-label="Collections and tags" class="flex flex-col gap-5">
    <!-- RouterLink marks every query of the same route as active, so the current item is set here instead. -->
    <RouterLink
      v-slot="{ href, navigate }"
      :to="buildScopeRoute({ collectionId: null, tagId: null })"
      custom
    >
      <a
        :href="href"
        :class="linkClass"
        :aria-current="view.collectionId === null && view.tagId === null ? 'page' : undefined"
        @click="navigate"
      >
        <LibraryBig aria-hidden="true" class="size-4 shrink-0" />
        All items
      </a>
    </RouterLink>

    <p role="status" class="sr-only">{{ statusMessage }}</p>

    <div v-if="status === 'loading'" class="flex flex-col gap-2" aria-hidden="true">
      <Skeleton v-for="row in 5" :key="row" class="h-6 w-full motion-reduce:animate-none" />
    </div>
    <div v-else-if="status === 'error' || facets === null" class="flex flex-col items-start gap-2">
      <p class="text-sm text-muted-foreground">Collections and tags couldn’t load.</p>
      <Button type="button" variant="outline" size="sm" @click="emit('retry')">Try Again</Button>
    </div>
    <template v-else>
      <section :aria-labelledby="collectionsHeadingId" class="flex flex-col gap-1.5">
        <div class="flex items-center justify-between gap-2 pe-1">
          <h2
            :id="collectionsHeadingId"
            ref="collectionsHeading"
            tabindex="-1"
            :class="headingClass"
          >
            Collections
          </h2>
          <Button
            type="button"
            variant="ghost"
            size="icon-xs"
            aria-label="New collection"
            title="New collection"
            @click="openNameDialog({ kind: 'create' })"
          >
            <Plus aria-hidden="true" />
          </Button>
        </div>
        <p v-if="facets.collections.length === 0" class="px-2 text-sm text-muted-foreground">
          No collections yet.
        </p>
        <ul v-else class="flex flex-col gap-0.5">
          <motion.li
            v-for="facet in facets.collections"
            :key="facet.id"
            :initial="isFirstListShown ? arrivalChipMotion.initial : false"
            :animate="arrivalChipMotion.animate"
            :transition="arrivalChipMotion.transition"
            class="flex items-center gap-0.5"
          >
            <RouterLink
              v-slot="{ href, navigate }"
              :to="buildScopeRoute({ collectionId: facet.id, tagId: null })"
              custom
            >
              <a
                :href="href"
                :class="linkClass"
                class="min-w-0 flex-1"
                :aria-current="view.collectionId === facet.id ? 'page' : undefined"
                @click="navigate"
              >
                <Folder aria-hidden="true" class="size-4 shrink-0" />
                <span class="min-w-0 flex-1 truncate">{{ facet.name }}</span>
                <span class="text-xs text-muted-foreground tabular-nums">
                  {{ facet.itemCount
                  }}<span class="sr-only">{{ facet.itemCount === 1 ? ' item' : ' items' }}</span>
                </span>
              </a>
            </RouterLink>
            <DropdownMenu>
              <DropdownMenuTrigger as-child>
                <Button
                  type="button"
                  variant="ghost"
                  size="icon-xs"
                  class="text-muted-foreground"
                  :aria-label="`Actions for ${facet.name}`"
                >
                  <Ellipsis aria-hidden="true" />
                </Button>
              </DropdownMenuTrigger>
              <DropdownMenuContent align="end" class="w-40">
                <DropdownMenuItem @select="openNameDialog({ kind: 'rename', collection: facet })">
                  <Pencil aria-hidden="true" />
                  Rename…
                </DropdownMenuItem>
                <DropdownMenuSeparator />
                <DropdownMenuItem variant="destructive" @select="askToDelete(facet)">
                  <Trash aria-hidden="true" />
                  Delete…
                </DropdownMenuItem>
              </DropdownMenuContent>
            </DropdownMenu>
          </motion.li>
        </ul>
      </section>

      <section :aria-labelledby="tagsHeadingId" class="flex flex-col gap-1.5">
        <h2 :id="tagsHeadingId" :class="headingClass">Tags</h2>
        <p v-if="facets.tags.length === 0" class="px-2 text-sm text-muted-foreground">
          No tags yet.
        </p>
        <ul v-else class="flex flex-col gap-0.5">
          <li v-for="facet in facets.tags" :key="facet.id">
            <RouterLink
              v-slot="{ href, navigate }"
              :to="buildScopeRoute({ collectionId: null, tagId: facet.id })"
              custom
            >
              <a
                :href="href"
                :class="linkClass"
                :aria-current="view.tagId === facet.id ? 'page' : undefined"
                @click="navigate"
              >
                <Hash aria-hidden="true" class="size-4 shrink-0" />
                <span class="min-w-0 flex-1 truncate">{{ facet.name }}</span>
                <span class="text-xs text-muted-foreground tabular-nums">
                  {{ facet.itemCount
                  }}<span class="sr-only">{{ facet.itemCount === 1 ? ' item' : ' items' }}</span>
                </span>
              </a>
            </RouterLink>
          </li>
        </ul>
      </section>
    </template>

    <CollectionNameDialog
      v-model:open="isNameDialogOpen"
      v-bind="nameDialog"
      @saved="onNameSaved"
      @session-ended="emit('sessionEnded')"
    />

    <AlertDialog v-model:open="isDeleteOpen">
      <AlertDialogContent @close-auto-focus="onDeleteCloseFocus">
        <AlertDialogHeader>
          <AlertDialogTitle>Delete {{ pendingDelete?.name }}?</AlertDialogTitle>
          <AlertDialogDescription>
            Only the collection goes away. Its items stay in your library and in any other
            collections.
          </AlertDialogDescription>
        </AlertDialogHeader>
        <p v-if="deleteError" role="alert" class="text-sm text-destructive">{{ deleteError }}</p>
        <AlertDialogFooter>
          <AlertDialogCancel :disabled="isDeleting">Keep Collection</AlertDialogCancel>
          <Button type="button" variant="destructive" :disabled="isDeleting" @click="confirmDelete">
            {{ isDeleting ? 'Deleting…' : 'Delete Collection' }}
          </Button>
        </AlertDialogFooter>
      </AlertDialogContent>
    </AlertDialog>
  </nav>
</template>
