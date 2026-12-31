<script setup lang="ts">
import { ImageUp } from '@lucide/vue'
import { useDropZone, useObjectUrl } from '@vueuse/core'
import { shallowRef, useId, useTemplateRef } from 'vue'
import SavedItemNotice from '@/components/save/SavedItemNotice.vue'
import { Button } from '@/components/ui/button'
import { unreachableMessage } from '@/lib/authApi'
import { checkSavedImage, describeSaveFailure, saveImageToVault } from '@/lib/directSaveApi'
import { describeOwnerFailure } from '@/lib/ownerSession'
import { rasterImageTypes } from '@/lib/rasterImage'

const emit = defineEmits<{
  /** The browser session ended; the parent should send the owner to sign in. */
  sessionEnded: []
}>()

const headingId = useId()
const hintId = useId()
const errorId = useId()
const image = shallowRef<File | null>(null)
/** Shows the chosen image without uploading it; the URL is revoked when the image changes. */
const previewUrl = useObjectUrl(image)
const hasPreviewFailed = shallowRef(false)
const errorMessage = shallowRef('')
const isSaving = shallowRef(false)
const savedItemId = shallowRef<string | null>(null)
const fileInput = useTemplateRef('fileInput')
const dropZone = useTemplateRef('dropZone')

/** Keeps one pasted, dropped or chosen image that passes the type and size checks. */
function choose(files: readonly File[]) {
  savedItemId.value = null
  if (files.length !== 1) {
    errorMessage.value = 'Choose one image at a time.'
    return
  }
  const problem = checkSavedImage(files[0]!)
  if (problem !== null) {
    errorMessage.value = problem
    return
  }
  errorMessage.value = ''
  hasPreviewFailed.value = false
  image.value = files[0]!
}

/** Takes an image from the clipboard. */
function onPaste(event: ClipboardEvent) {
  const files = Array.from(event.clipboardData?.files ?? [])
  if (files.length === 0) return
  event.preventDefault()
  choose(files)
}

/** Takes the file chosen in the picker, the keyboard path. */
function onFileChosen(event: Event) {
  const input = event.target as HTMLInputElement
  const files = Array.from(input.files ?? [])
  // Clear the picker so choosing the same file again still works.
  input.value = ''
  if (files.length > 0) choose(files)
}

const { isOverDropZone } = useDropZone(dropZone, {
  checkValidity: (items) =>
    Array.from(items).some((item) => item.kind === 'file' || item.type === 'text/uri-list'),
  onDrop: (files) => {
    if (files === null) {
      // The browser never downloads a dropped link; the server fetches only addresses given above.
      errorMessage.value =
        'Violet can’t save a dropped link as an image. Save the image file first, or paste the page address above.'
      return
    }
    choose(files)
  },
})

/** Uploads the chosen image's bytes to Vault. */
async function save() {
  const chosen = image.value
  if (chosen === null) {
    errorMessage.value = 'Choose, paste or drop an image first.'
    return
  }
  if (isSaving.value) return
  savedItemId.value = null
  errorMessage.value = ''
  isSaving.value = true
  try {
    const response = await saveImageToVault(chosen)
    if (response.status === 200 && response.body !== null) {
      savedItemId.value = response.body.id
      // Keep a replacement chosen, pasted or dropped during the upload.
      if (image.value === chosen) image.value = null
      return
    }
    if (response.status === 401) {
      const message = await describeOwnerFailure(response, () => emit('sessionEnded'))
      if (message !== null) errorMessage.value = message
      return
    }
    errorMessage.value = describeSaveFailure(response, 'image')
  } catch {
    errorMessage.value = unreachableMessage
  } finally {
    isSaving.value = false
  }
}
</script>

<template>
  <section :aria-labelledby="headingId" class="flex flex-col gap-4 rounded-xl border p-4">
    <div class="flex items-center gap-2">
      <ImageUp aria-hidden="true" class="size-5 text-muted-foreground" />
      <h2 :id="headingId" class="text-lg font-semibold">Save an image</h2>
    </div>
    <form
      method="post"
      :aria-labelledby="headingId"
      class="flex flex-col gap-3"
      @submit.prevent="save"
    >
      <div
        ref="dropZone"
        :data-over="isOverDropZone"
        class="flex flex-col items-start gap-3 rounded-xl border border-dashed p-4 transition-[border-color,background-color] duration-150 data-[over=true]:border-primary data-[over=true]:bg-primary/5 motion-reduce:transition-none"
        @paste="onPaste"
      >
        <p :id="hintId" class="text-sm text-pretty text-muted-foreground">
          Choose an image, or paste or drop one here. JPEG, PNG, WebP or GIF up to 16&nbsp;MB. It
          goes straight to Vault.
        </p>
        <Button
          type="button"
          variant="outline"
          :aria-describedby="errorMessage ? `${hintId} ${errorId}` : hintId"
          @click="fileInput?.click()"
        >
          <ImageUp aria-hidden="true" />
          {{ image ? 'Choose Another Image' : 'Choose Image' }}
        </Button>
        <input
          ref="fileInput"
          type="file"
          :accept="rasterImageTypes.join(',')"
          class="hidden"
          tabindex="-1"
          aria-hidden="true"
          @change="onFileChosen"
        />
        <figure v-if="image && previewUrl" class="flex flex-col gap-2">
          <img
            v-if="!hasPreviewFailed"
            :src="previewUrl"
            alt="The image you chose"
            width="256"
            height="256"
            class="max-h-64 w-auto max-w-full rounded-lg border object-contain"
            @error="hasPreviewFailed = true"
          />
          <figcaption class="text-sm break-all text-muted-foreground">{{ image.name }}</figcaption>
        </figure>
      </div>
      <p v-if="errorMessage" :id="errorId" role="alert" class="text-sm text-destructive">
        {{ errorMessage }}
      </p>
      <Button type="submit" class="h-10 self-start" :disabled="isSaving">
        {{ isSaving ? 'Saving…' : 'Save Image' }}
      </Button>
    </form>
    <SavedItemNotice :item-id="savedItemId" label="Image saved to Vault." />
  </section>
</template>
