<script setup lang="ts">
import { Folder, FolderPlus, X } from '@lucide/vue'
import { motion } from 'motion-v'
import {
  computed,
  nextTick,
  onMounted,
  onScopeDispose,
  reactive,
  shallowRef,
  useId,
  useTemplateRef,
  watch,
} from 'vue'
import { RouterLink } from 'vue-router'
import type { RouteLocationRaw } from 'vue-router'
import { Badge } from '@/components/ui/badge'
import { Button } from '@/components/ui/button'
import { Checkbox } from '@/components/ui/checkbox'
import {
  Dialog,
  DialogClose,
  DialogContent,
  DialogDescription,
  DialogFooter,
  DialogHeader,
  DialogTitle,
} from '@/components/ui/dialog'
import { Label } from '@/components/ui/label'
import { Skeleton } from '@/components/ui/skeleton'
import { unreachableMessage } from '@/lib/authApi'
import { changeItemCollections, fetchCollections } from '@/lib/curationApi'
import type { ItemCollectionChanges } from '@/lib/curationApi'
import type { ItemCollection, LibraryFacet } from '@/lib/libraryApi'
import { defaultLibraryView, toLibraryQuery } from '@/lib/libraryView'
import { arrivalChipMotion } from '@/lib/motion'
import { describeOwnerFailure } from '@/lib/ownerSession'

/** Props accepted by the `ItemCollections` section on an item page. */
interface ItemCollectionsProps {
  /** Capture whose collection memberships are shown and changed. */
  itemId: string
  /** Collections the item belongs to, from the single-item read. */
  collections: ItemCollection[]
}

const props = defineProps<ItemCollectionsProps>()

const emit = defineEmits<{
  /** A membership changed on the server; the parent should read the item again. */
  changed: []
  /** The browser session ended; the parent should send the owner to sign in. */
  sessionEnded: []
}>()

const headingId = useId()
/** Prefix of the picker's checkbox IDs, which pair each box with its label. */
const checkboxIdPrefix = useId()
const heading = useTemplateRef<HTMLHeadingElement>('heading')
const statusMessage = shallowRef('')
const errorMessage = shallowRef('')
const isBusy = shallowRef(false)
/** Chips already on screen when the page opens appear at once; later ones fade in. */
const hasMounted = shallowRef(false)
onMounted(() => {
  hasMounted.value = true
})

const isPickerOpen = shallowRef(false)
const pickerStatus = shallowRef<'loading' | 'ready' | 'error'>('loading')
const pickerError = shallowRef('')
const pickerCollections = shallowRef<LibraryFacet[]>([])
const memberIds = computed(() => new Set(props.collections.map((collection) => collection.id)))
/** Absence from a page is never an instruction to remove a membership. */
const choices = reactive(new Map<string, boolean>())

/** Ignore choices that disappeared from the list after a failed save. */
const pendingChanges = computed<ItemCollectionChanges>(() => {
  const ids = pickerCollections.value.map((collection) => collection.id)
  return {
    addTo: ids.filter((id) => choices.get(id) === true && !memberIds.value.has(id)),
    removeFrom: ids.filter((id) => choices.get(id) === false && memberIds.value.has(id)),
  }
})
const changeCount = computed(
  () => pendingChanges.value.addTo.length + pendingChanges.value.removeFrom.length,
)
let collectionRequest: AbortController | undefined
watch(isPickerOpen, (open) => {
  if (!open) collectionRequest?.abort()
})
onScopeDispose(() => collectionRequest?.abort())

/** Opens the picker with the item's memberships ticked and reads the current collection list. */
async function openPicker() {
  statusMessage.value = ''
  errorMessage.value = ''
  pickerError.value = ''
  choices.clear()
  isPickerOpen.value = true
  await loadCollections()
}

/** Reads the collections available in the picker. */
async function loadCollections() {
  collectionRequest?.abort()
  collectionRequest = new AbortController()
  const { signal } = collectionRequest
  pickerStatus.value = 'loading'
  try {
    const response = await fetchCollections(signal)
    if (signal.aborted) return
    if (response.status === 200 && Array.isArray(response.body)) {
      pickerCollections.value = response.body
      pickerStatus.value = 'ready'
      return
    }
    const message = await describeOwnerFailure(response, () => emit('sessionEnded'))
    if (signal.aborted || message === null) return
    pickerError.value = message
  } catch {
    if (signal.aborted) return
    pickerError.value = unreachableMessage
  }
  pickerStatus.value = 'error'
}

/**
 * Sends one membership change and reports the outcome. Returns whether the server applied it.
 * Controls are disabled meanwhile so two changes cannot race.
 */
async function applyChange(changes: ItemCollectionChanges, doneMessage: string) {
  if (isBusy.value) return false
  isBusy.value = true
  errorMessage.value = ''
  pickerError.value = ''
  statusMessage.value = ''
  try {
    const response = await changeItemCollections(props.itemId, changes)
    if (response.status === 204) {
      statusMessage.value = doneMessage
      emit('changed')
      return true
    }
    let message: string | null
    if (response.status === 404) {
      message =
        'A collection or this item is no longer there. Nothing changed; the list has been refreshed.'
      emit('changed')
      if (isPickerOpen.value) void loadCollections()
    } else {
      message = await describeOwnerFailure(response, () => emit('sessionEnded'))
      if (message === null) return false
    }
    if (isPickerOpen.value) pickerError.value = message
    else errorMessage.value = message
  } catch {
    if (isPickerOpen.value) pickerError.value = unreachableMessage
    else errorMessage.value = unreachableMessage
  } finally {
    isBusy.value = false
  }
  return false
}

/** Saves the picker's ticks as one change and closes it. */
async function savePicker() {
  if (pickerStatus.value !== 'ready' || changeCount.value === 0 || changeCount.value > 100) return
  const { addTo, removeFrom } = pendingChanges.value
  const parts = []
  if (addTo.length > 0) parts.push(`added to ${describeCount(addTo.length)}`)
  if (removeFrom.length > 0) parts.push(`removed from ${describeCount(removeFrom.length)}`)
  if (await applyChange(pendingChanges.value, `Item ${parts.join(' and ')}.`)) {
    isPickerOpen.value = false
  }
}

/** Describes a number of collections, such as "2 collections". */
function describeCount(count: number) {
  return `${count} ${count === 1 ? 'collection' : 'collections'}`
}

/**
 * Takes the item out of one collection from its chip. The chip's button goes away with it, so
 * focus moves to the section heading instead of falling back to the page.
 */
async function removeFrom(collection: ItemCollection) {
  if (
    await applyChange(
      { addTo: [], removeFrom: [collection.id] },
      `Removed from ${collection.name}.`,
    )
  ) {
    await nextTick()
    heading.value?.focus()
  }
}

/** Opens the library filtered to one collection, with the default tier, media and layout. */
function collectionRoute(collectionId: string): RouteLocationRaw {
  return { name: 'home', query: toLibraryQuery({ ...defaultLibraryView, collectionId }) }
}
</script>

<template>
  <section :aria-labelledby="headingId" class="flex flex-col gap-4">
    <div class="flex flex-wrap items-center justify-between gap-2">
      <h2
        :id="headingId"
        ref="heading"
        tabindex="-1"
        class="text-lg font-semibold outline-none focus-visible:rounded-sm focus-visible:ring-2 focus-visible:ring-ring"
      >
        Collections
      </h2>
      <Button type="button" variant="outline" :disabled="isBusy" @click="openPicker">
        <FolderPlus aria-hidden="true" />
        Choose Collections
      </Button>
    </div>

    <ul v-if="collections.length > 0" :aria-labelledby="headingId" class="flex flex-wrap gap-2">
      <motion.li
        v-for="collection in collections"
        :key="collection.id"
        :initial="hasMounted ? arrivalChipMotion.initial : false"
        :animate="arrivalChipMotion.animate"
        :transition="arrivalChipMotion.transition"
        class="inline-flex items-center gap-0.5"
      >
        <Badge variant="secondary" as-child class="h-6 text-sm">
          <RouterLink :to="collectionRoute(collection.id)">
            <Folder aria-hidden="true" />
            {{ collection.name }}
          </RouterLink>
        </Badge>
        <Button
          type="button"
          variant="ghost"
          size="icon-xs"
          :disabled="isBusy"
          :aria-label="`Remove from ${collection.name}`"
          @click="removeFrom(collection)"
        >
          <X aria-hidden="true" />
        </Button>
      </motion.li>
    </ul>
    <p v-else class="text-sm text-muted-foreground">Not in any collection yet.</p>

    <p v-if="errorMessage" role="alert" class="text-sm text-destructive">{{ errorMessage }}</p>
    <p role="status" class="sr-only">{{ statusMessage }}</p>

    <Dialog v-model:open="isPickerOpen">
      <DialogContent>
        <form class="flex flex-col gap-4" novalidate @submit.prevent="savePicker">
          <DialogHeader>
            <DialogTitle>Choose collections</DialogTitle>
            <DialogDescription>
              Tick a collection to add this item or untick it to remove it. Collections not shown
              here stay unchanged.
            </DialogDescription>
          </DialogHeader>

          <div v-if="pickerStatus === 'loading'" class="flex flex-col gap-2">
            <p role="status" class="sr-only">Loading collections…</p>
            <Skeleton
              v-for="row in 3"
              :key="row"
              class="h-6 w-full motion-reduce:animate-none"
              aria-hidden="true"
            />
          </div>
          <div v-else-if="pickerStatus === 'error'" class="flex flex-col items-start gap-2">
            <p role="alert" class="text-sm text-destructive">{{ pickerError }}</p>
            <Button type="button" variant="outline" size="sm" @click="loadCollections">
              Try Again
            </Button>
          </div>
          <p v-else-if="pickerCollections.length === 0" class="text-sm text-muted-foreground">
            No collections yet. Create one from the
            <RouterLink
              :to="{ name: 'home' }"
              class="font-medium text-foreground underline underline-offset-4 hover:text-primary"
              >library sidebar</RouterLink
            >.
          </p>
          <fieldset v-else class="flex flex-col gap-1">
            <legend class="sr-only">Collections</legend>
            <ul class="flex max-h-72 flex-col gap-1 overflow-y-auto overscroll-contain">
              <li
                v-for="collection in pickerCollections"
                :key="collection.id"
                class="flex items-center gap-3 rounded-md px-1 py-1.5"
              >
                <Checkbox
                  :id="`${checkboxIdPrefix}-${collection.id}`"
                  :model-value="choices.get(collection.id) ?? memberIds.has(collection.id)"
                  :disabled="isBusy"
                  @update:model-value="
                    typeof $event === 'boolean' && choices.set(collection.id, $event)
                  "
                />
                <Label :for="`${checkboxIdPrefix}-${collection.id}`" class="min-w-0 flex-1">
                  <span class="truncate">{{ collection.name }}</span>
                  <span class="ms-auto text-xs font-normal text-muted-foreground tabular-nums">
                    {{ collection.itemCount
                    }}<span class="sr-only">{{
                      collection.itemCount === 1 ? ' item' : ' items'
                    }}</span>
                  </span>
                </Label>
              </li>
            </ul>
          </fieldset>

          <p
            v-if="pickerStatus === 'ready' && changeCount > 100"
            role="alert"
            class="text-sm text-destructive"
          >
            Change up to 100 memberships at a time. You’ve selected {{ changeCount }} changes.
          </p>
          <p
            v-else-if="pickerStatus === 'ready' && pickerError"
            role="alert"
            class="text-sm text-destructive"
          >
            {{ pickerError }}
          </p>

          <DialogFooter>
            <DialogClose as-child>
              <Button type="button" variant="outline" :disabled="isBusy">Cancel</Button>
            </DialogClose>
            <Button
              type="submit"
              :disabled="
                isBusy || pickerStatus !== 'ready' || changeCount === 0 || changeCount > 100
              "
            >
              {{ isBusy ? 'Saving…' : 'Save Collections' }}
            </Button>
          </DialogFooter>
        </form>
      </DialogContent>
    </Dialog>
  </section>
</template>
