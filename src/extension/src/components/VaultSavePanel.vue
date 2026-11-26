<script setup lang="ts">
import { nextTick, onMounted, shallowRef, useTemplateRef } from 'vue'
import { browser } from 'wxt/browser'
import ActionButton from '@/components/ActionButton.vue'
import { backgroundUnavailableMessage } from '@/composables/useExtensionStatus'
import { describeVaultProblem } from '@/lib/statusText'
import {
  checkExplicitSaveTab,
  maxVaultNotesChars,
  maxVaultTagChars,
  maxVaultTags,
  parseVaultTags,
  requestVaultPageSave,
} from '@/lib/vaultCapture'
import type { VaultSaveProblem } from '@/lib/vaultCapture'

/**
 * **Save to Vault** for the tab the popup was opened on. The popup reads that tab once when it
 * opens and asks the background to save exactly that tab at that address, so a page the owner
 * did not see is never saved. Private windows, non-web pages and Violet's own pages show why
 * they cannot be saved instead of the form.
 */
const props = defineProps<{ serverOrigin: string }>()
const emit = defineEmits<{ saved: [] }>()

/** The tab shown in the popup, as the browser reported it when the popup opened. */
interface CurrentPage {
  tabId: number
  url: string
  title: string
}

const page = shallowRef<CurrentPage | null>(null)
const pageProblem = shallowRef<VaultSaveProblem | null>(null)
const isChecking = shallowRef(true)
const tags = shallowRef('')
const notes = shallowRef('')
const tagsError = shallowRef('')
const isSaving = shallowRef(false)
const outcome = shallowRef('')
const tagsInput = useTemplateRef<HTMLInputElement>('tagsInput')
const notesInput = useTemplateRef<HTMLTextAreaElement>('notesInput')

onMounted(async () => {
  try {
    const [tab] = await browser.tabs.query({ active: true, currentWindow: true })
    if (tab?.id === undefined || tab.url === undefined) {
      pageProblem.value = 'unsupported-page'
      return
    }
    const allowed = checkExplicitSaveTab(tab, props.serverOrigin)
    if (!allowed.ok) {
      pageProblem.value = allowed.problem
      return
    }
    page.value = { tabId: tab.id, url: tab.url, title: tab.title?.trim() || allowed.url }
  } catch {
    pageProblem.value = 'page-unavailable'
  } finally {
    isChecking.value = false
  }
})

/** Checks the tags, then asks the background to save the page and reports how it went. */
async function save() {
  if (page.value === null || isSaving.value) {
    return
  }
  const parsedTags = parseVaultTags(tags.value)
  if (parsedTags === null) {
    tagsError.value = `Use up to ${maxVaultTags} tags of up to ${maxVaultTagChars} characters each.`
    await nextTick()
    tagsInput.value?.focus()
    return
  }
  if (notes.value.includes('\0')) {
    outcome.value = 'Notes can’t contain null characters.'
    await nextTick()
    notesInput.value?.focus()
    return
  }
  tagsError.value = ''
  isSaving.value = true
  outcome.value = ''
  try {
    const reply = await requestVaultPageSave({
      tabId: page.value.tabId,
      url: page.value.url,
      tags: parsedTags,
      notes: notes.value,
    })
    if (reply === null) {
      outcome.value = backgroundUnavailableMessage
    } else if (reply.ok) {
      outcome.value = reply.withScreenshot
        ? 'Saved with a screenshot. It goes to Vault as soon as the server answers.'
        : 'Saved. It goes to Vault as soon as the server answers.'
      tags.value = ''
      notes.value = ''
      emit('saved')
    } else {
      outcome.value = describeVaultProblem(reply.problem)
    }
  } finally {
    isSaving.value = false
  }
}
</script>

<template>
  <section aria-labelledby="vault-heading" class="flex flex-col gap-3">
    <h2 id="vault-heading" class="text-base font-semibold">Save to Vault</h2>
    <p v-if="isChecking" class="text-sm">Checking this page…</p>
    <p v-else-if="pageProblem" class="text-sm text-pretty">
      {{ describeVaultProblem(pageProblem) }}
    </p>
    <form v-else-if="page" class="flex flex-col gap-3" novalidate @submit.prevent="save">
      <p class="text-sm break-words text-neutral-600 dark:text-neutral-400">{{ page.title }}</p>
      <div class="flex flex-col gap-1.5">
        <label for="vault-tags" class="text-sm font-medium">Tags</label>
        <p id="vault-tags-hint" class="text-sm text-neutral-600 dark:text-neutral-400">
          Separate tags with commas.
        </p>
        <input
          id="vault-tags"
          ref="tagsInput"
          v-model="tags"
          name="tags"
          type="text"
          autocomplete="off"
          autocapitalize="none"
          autocorrect="off"
          spellcheck="false"
          enterkeyhint="done"
          :aria-invalid="tagsError ? 'true' : undefined"
          :aria-describedby="tagsError ? 'vault-tags-hint vault-tags-error' : 'vault-tags-hint'"
          class="h-10 rounded-lg border border-neutral-400 bg-transparent px-3 text-base outline-none focus-visible:ring-3 focus-visible:ring-violet-500/50 aria-invalid:border-red-600 dark:border-neutral-600"
          @input="tagsError = ''"
        />
        <p v-if="tagsError" id="vault-tags-error" class="text-sm text-red-700 dark:text-red-400">
          {{ tagsError }}
        </p>
      </div>
      <div class="flex flex-col gap-1.5">
        <label for="vault-notes" class="text-sm font-medium">Notes</label>
        <textarea
          id="vault-notes"
          ref="notesInput"
          v-model="notes"
          name="notes"
          rows="3"
          autocomplete="off"
          :maxlength="maxVaultNotesChars"
          class="rounded-lg border border-neutral-400 bg-transparent px-3 py-2 text-base outline-none focus-visible:ring-3 focus-visible:ring-violet-500/50 dark:border-neutral-600"
        />
      </div>
      <div class="flex flex-wrap gap-2">
        <ActionButton type="submit" variant="primary" :disabled="isSaving">
          {{ isSaving ? 'Saving…' : 'Save to Vault' }}
        </ActionButton>
      </div>
    </form>
    <p role="status" aria-live="polite" class="text-sm text-pretty empty:hidden">{{ outcome }}</p>
  </section>
</template>
