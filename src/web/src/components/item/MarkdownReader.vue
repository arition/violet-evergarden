<script setup lang="ts">
import { computed } from 'vue'
import { renderReaderMarkdown } from '@/lib/markdownReader'

/** Props accepted by the `MarkdownReader` content block. */
interface MarkdownReaderProps {
  /** Readable Markdown extracted from a captured page. It is untrusted. */
  markdown: string
}

const props = defineProps<MarkdownReaderProps>()

const nodes = computed(() => renderReaderMarkdown(props.markdown))

/** Renders the prepared nodes in place, since a template cannot hold a node list directly. */
const ReaderContent = () => nodes.value
</script>

<template>
  <!-- Formatted text of the capture, built only from allowlisted elements. -->
  <div class="flex max-w-prose min-w-0 flex-col gap-4 text-base leading-7 break-words">
    <ReaderContent />
  </div>
</template>
