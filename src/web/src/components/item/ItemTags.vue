<script setup lang="ts">
import { Check, Plus, Sparkles, Tag, X } from '@lucide/vue'
import { motion } from 'motion-v'
import { computed, nextTick, onMounted, shallowRef, useId, useTemplateRef } from 'vue'
import { Badge } from '@/components/ui/badge'
import { Button } from '@/components/ui/button'
import { Input } from '@/components/ui/input'
import { Label } from '@/components/ui/label'
import { describeAuthFailure, unreachableMessage } from '@/lib/authApi'
import { acceptAiTag, addManualTag, maxTagNameLength, removeTag } from '@/lib/curationApi'
import type { ItemTag } from '@/lib/libraryApi'
import { tagArrivalMotion } from '@/lib/motion'
import type { OwnerApiResponse } from '@/lib/ownerApi'
import { confirmOwnerSessionOrEnd } from '@/lib/ownerSession'

/** Props accepted by the `ItemTags` section on an item page. */
interface ItemTagsProps {
  /** Capture whose manual and AI-suggested tag assignments are shown and edited. */
  itemId: string
  /** Current tag assignments from the single-item read. */
  tags: ItemTag[]
}

const props = defineProps<ItemTagsProps>()

const emit = defineEmits<{
  /** A tag changed on the server; the parent should read the item again. */
  changed: []
  /** The browser session ended; the parent should send the owner to sign in. */
  sessionEnded: []
}>()

const headingId = useId()
const manualHeadingId = useId()
const aiHeadingId = useId()
const inputId = useId()
const errorId = useId()

const manualTags = computed(() => props.tags.filter((tag) => tag.source === 'manual'))
const aiTags = computed(() => props.tags.filter((tag) => tag.source === 'ai'))
const newTagName = shallowRef('')
const isBusy = shallowRef(false)
const errorMessage = shallowRef('')
const statusMessage = shallowRef('')
const heading = useTemplateRef<HTMLHeadingElement>('heading')
const inputElement = useTemplateRef<InstanceType<typeof Input>>('inputElement')
/** Chips already on screen when the page opens appear at once; later ones fade in. */
const hasMounted = shallowRef(false)
onMounted(() => {
  hasMounted.value = true
})

/**
 * Sends one tag change and reports the outcome. Returns whether the server applied it. Every
 * control is disabled meanwhile so two changes cannot race.
 */
async function applyTagChange(request: () => Promise<OwnerApiResponse>, doneMessage: string) {
  if (isBusy.value) return false
  isBusy.value = true
  errorMessage.value = ''
  statusMessage.value = ''
  try {
    const response = await request()
    if (response.status === 204) {
      statusMessage.value = doneMessage
      emit('changed')
      return true
    }
    if (response.status === 401) {
      if (!(await confirmOwnerSessionOrEnd(() => emit('sessionEnded')))) return false
      errorMessage.value = 'Violet couldn’t save that change. Try again.'
    } else if (response.status === 404) {
      errorMessage.value = 'That tag or item is no longer there. The list has been refreshed.'
      emit('changed')
    } else if (response.status === 400) {
      errorMessage.value = `Use a tag name of 1 to ${maxTagNameLength} characters.`
    } else {
      errorMessage.value = describeAuthFailure(response)
    }
  } catch {
    errorMessage.value = unreachableMessage
  } finally {
    isBusy.value = false
  }
  return false
}

/** Adds the typed name as a manual tag and clears the field on success. */
async function addTag() {
  const name = newTagName.value.trim()
  if (name === '') {
    errorMessage.value = 'Enter a tag name.'
    inputElement.value?.$el.focus()
    return
  }
  if (await applyTagChange(() => addManualTag(props.itemId, name), `Added tag ${name}.`)) {
    newTagName.value = ''
  }
}

/**
 * Runs an accept or remove from a chip's button. The button goes away with its chip, so focus
 * moves to the section heading instead of falling back to the page.
 */
async function changeChip(request: () => Promise<OwnerApiResponse>, doneMessage: string) {
  if (await applyTagChange(request, doneMessage)) {
    await nextTick()
    heading.value?.focus()
  }
}
</script>

<template>
  <section :aria-labelledby="headingId" class="flex flex-col gap-4">
    <h2
      :id="headingId"
      ref="heading"
      tabindex="-1"
      class="text-lg font-semibold outline-none focus-visible:rounded-sm focus-visible:ring-2 focus-visible:ring-ring"
    >
      Tags
    </h2>

    <div class="flex flex-col gap-2">
      <h3 :id="manualHeadingId" class="text-sm font-medium">Your tags</h3>
      <ul
        v-if="manualTags.length > 0"
        :aria-labelledby="manualHeadingId"
        class="flex flex-wrap gap-2"
      >
        <motion.li
          v-for="tag in manualTags"
          :key="tag.id"
          :initial="hasMounted ? tagArrivalMotion.initial : false"
          :animate="tagArrivalMotion.animate"
          :transition="tagArrivalMotion.transition"
          class="inline-flex items-center gap-0.5"
        >
          <Badge variant="secondary" class="h-6 text-sm">
            <Tag aria-hidden="true" />
            {{ tag.name }}
          </Badge>
          <Button
            type="button"
            variant="ghost"
            size="icon-xs"
            :disabled="isBusy"
            :aria-label="`Remove tag ${tag.name}`"
            @click="
              changeChip(() => removeTag(itemId, 'manual', tag.id), `Removed tag ${tag.name}.`)
            "
          >
            <X aria-hidden="true" />
          </Button>
        </motion.li>
      </ul>
      <p v-else class="text-sm text-muted-foreground">No tags yet.</p>
    </div>

    <div v-if="aiTags.length > 0" class="flex flex-col gap-2">
      <h3 :id="aiHeadingId" class="inline-flex items-center gap-1.5 text-sm font-medium">
        <Sparkles aria-hidden="true" class="size-4 text-muted-foreground" />
        Suggested by AI
      </h3>
      <p class="text-sm text-muted-foreground">
        AI suggestions stay separate from your tags until you accept them.
      </p>
      <ul :aria-labelledby="aiHeadingId" class="flex flex-wrap gap-2">
        <motion.li
          v-for="tag in aiTags"
          :key="tag.id"
          :initial="hasMounted ? tagArrivalMotion.initial : false"
          :animate="tagArrivalMotion.animate"
          :transition="tagArrivalMotion.transition"
          class="inline-flex items-center gap-1 rounded-full border border-dashed py-0.5 pr-0.5 pl-2"
        >
          <Sparkles aria-hidden="true" class="size-3 text-muted-foreground" />
          <span class="text-sm">{{ tag.name }}</span>
          <span class="sr-only">(AI suggestion)</span>
          <Button
            type="button"
            variant="outline"
            size="xs"
            :disabled="isBusy"
            @click="changeChip(() => acceptAiTag(itemId, tag.id), `Accepted tag ${tag.name}.`)"
          >
            <Check aria-hidden="true" />
            Accept<span class="sr-only"> AI tag {{ tag.name }}</span>
          </Button>
          <Button
            type="button"
            variant="ghost"
            size="icon-xs"
            :disabled="isBusy"
            :aria-label="`Remove AI tag ${tag.name}`"
            @click="
              changeChip(() => removeTag(itemId, 'ai', tag.id), `Removed AI tag ${tag.name}.`)
            "
          >
            <X aria-hidden="true" />
          </Button>
        </motion.li>
      </ul>
    </div>

    <form class="flex flex-col gap-2" novalidate @submit.prevent="addTag">
      <Label :for="inputId">Add a tag</Label>
      <div class="flex gap-2">
        <Input
          :id="inputId"
          ref="inputElement"
          v-model="newTagName"
          name="tag"
          autocomplete="off"
          :maxlength="maxTagNameLength"
          :aria-invalid="errorMessage ? true : undefined"
          :aria-describedby="errorMessage ? errorId : undefined"
          class="max-w-xs"
          @input="errorMessage = ''"
        />
        <Button type="submit" variant="outline" :disabled="isBusy">
          <Plus aria-hidden="true" />
          Add Tag
        </Button>
      </div>
    </form>

    <p v-if="errorMessage" :id="errorId" role="alert" class="text-sm text-destructive">
      {{ errorMessage }}
    </p>
    <p role="status" class="sr-only">{{ statusMessage }}</p>
  </section>
</template>
