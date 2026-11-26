<script setup lang="ts">
import { ImageUp, Search } from '@lucide/vue'
import { useDropZone } from '@vueuse/core'
import { computed, shallowRef, useId, useTemplateRef } from 'vue'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { checkQueryImage, maxSearchQueryLength, queryImageTypes } from '@/lib/searchApi'

/** The words in the search box. The parent clears it when the owner leaves search. */
const text = defineModel<string>('text', { required: true })

const emit = defineEmits<{
  /** Search by words. The text is trimmed and not empty. */
  searchText: [text: string]
  /** Search by an image that passed the type and size checks. It is never stored. */
  searchImage: [image: File]
}>()

const inputId = useId()
const hintId = useId()
const errorId = useId()
const errorMessage = shallowRef('')

const inputElement = useTemplateRef<InstanceType<typeof Input>>('inputElement')
const fileInput = useTemplateRef('fileInput')
const dropZone = useTemplateRef('dropZone')

const describedBy = computed(() => (errorMessage.value ? `${hintId} ${errorId}` : hintId))

/** Runs a text search, or explains why the box can't be searched yet. */
function submitText() {
  const trimmed = text.value.trim()
  if (trimmed === '') {
    errorMessage.value = 'Type what you’re looking for, or paste an image.'
    focusInput()
    return
  }
  errorMessage.value = ''
  emit('searchText', trimmed)
}

/** Checks a pasted, dropped or chosen image and starts a search when it can be sent. */
function searchWithImage(files: readonly File[]) {
  if (files.length !== 1) {
    errorMessage.value = 'Use one image at a time.'
    return
  }
  const problem = checkQueryImage(files[0]!)
  if (problem !== null) {
    errorMessage.value = problem
    return
  }
  errorMessage.value = ''
  emit('searchImage', files[0]!)
}

/** Takes an image from the clipboard. Pasted text goes into the box as usual. */
function onPaste(event: ClipboardEvent) {
  const files = Array.from(event.clipboardData?.files ?? [])
  if (files.length === 0) return
  event.preventDefault()
  searchWithImage(files)
}

/** Takes the image chosen in the file picker, the keyboard path to image search. */
function onFileChosen(event: Event) {
  const input = event.target as HTMLInputElement
  const files = Array.from(input.files ?? [])
  // Clear the picker so choosing the same file again still starts a search.
  input.value = ''
  if (files.length > 0) searchWithImage(files)
}

// Accept dragged files and links. Plain text still drops into the box as usual.
const { isOverDropZone } = useDropZone(dropZone, {
  checkValidity: (items) =>
    Array.from(items).some((item) => item.kind === 'file' || item.type === 'text/uri-list'),
  onDrop: (files) => {
    if (files === null) {
      // Violet never fetches a dropped link: that would reach out to another site.
      errorMessage.value =
        'Violet can’t search a dropped link. Save the image first, then drop the file or choose it.'
      return
    }
    searchWithImage(files)
  },
})

function focusInput() {
  inputElement.value?.$el.focus()
}

defineExpose({ focusInput })
</script>

<template>
  <div role="search" class="flex flex-col gap-2">
    <form class="flex flex-col gap-2" @submit.prevent="submitText">
      <label :for="inputId" class="text-sm font-medium">Search your library</label>
      <div
        ref="dropZone"
        :data-over="isOverDropZone"
        class="flex flex-wrap items-center gap-2 rounded-xl border border-dashed p-2 transition-[border-color,background-color] duration-150 data-[over=true]:border-primary data-[over=true]:bg-primary/5"
        @paste="onPaste"
      >
        <Input
          :id="inputId"
          ref="inputElement"
          v-model="text"
          type="search"
          name="q"
          :maxlength="maxSearchQueryLength"
          autocomplete="off"
          autocapitalize="none"
          autocorrect="off"
          spellcheck="false"
          enterkeyhint="search"
          placeholder="A red bicycle, a recipe from last week…"
          :aria-invalid="errorMessage ? true : undefined"
          :aria-describedby="describedBy"
          class="min-w-48 flex-1"
          @input="errorMessage = ''"
        />
        <Button type="submit">
          <Search aria-hidden="true" />
          Search
        </Button>
        <Button type="button" variant="outline" @click="fileInput?.click()">
          <ImageUp aria-hidden="true" />
          Search by Image
        </Button>
        <input
          ref="fileInput"
          type="file"
          :accept="queryImageTypes.join(',')"
          class="hidden"
          tabindex="-1"
          aria-hidden="true"
          @change="onFileChosen"
        />
      </div>
      <p :id="hintId" class="text-xs text-pretty text-muted-foreground">
        Or paste or drop an image here to find similar ones. JPEG, PNG, WebP or GIF up to 8&nbsp;MB.
        The image is only used for this search and isn’t saved.
      </p>
      <p v-if="errorMessage" :id="errorId" role="alert" class="text-sm text-destructive">
        {{ errorMessage }}
      </p>
    </form>
  </div>
</template>
