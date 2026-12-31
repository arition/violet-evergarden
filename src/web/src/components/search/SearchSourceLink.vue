<script setup lang="ts">
import { ExternalLink, FileText } from '@lucide/vue'
import { computed } from 'vue'
import { RouterLink } from 'vue-router'
import { toExternalHref } from '@/lib/externalLink'
import type { SearchHit } from '@/lib/searchApi'

const props = defineProps<{ hit: SearchHit }>()

/** Whether this hit comes from a different source webpage than the hit itself. */
const hasSeparateSourcePage = computed(() => props.hit.sourcePageId !== props.hit.id)

/** A captured source page opens inside Violet. A hit that is its own source gets no link. */
const sourceItemId = computed(() => (hasSeparateSourcePage.value ? props.hit.sourcePageId : null))

/** Without a captured page, the original page opens on the web when its URL is safe. */
const externalHref = computed(() =>
  sourceItemId.value === null && hasSeparateSourcePage.value
    ? toExternalHref(props.hit.sourcePageUrl)
    : null,
)

/** The source page's host, shown so the owner can tell sources apart. */
const sourceHost = computed(() => {
  const href = toExternalHref(props.hit.sourcePageUrl)
  return href === null ? null : new URL(href).host
})

/** Raised above the card's own link, which covers the whole card. */
const linkClass =
  'relative z-10 inline-flex max-w-full min-w-0 items-center gap-1 self-start rounded-sm text-xs font-medium text-primary underline-offset-4 hover:underline focus-visible:ring-2 focus-visible:ring-ring focus-visible:outline-none'
</script>

<template>
  <RouterLink
    v-if="sourceItemId"
    :to="{ name: 'item', params: { id: sourceItemId } }"
    :class="linkClass"
  >
    <FileText aria-hidden="true" class="size-3.5 shrink-0" />
    <span class="truncate">
      Source page<template v-if="sourceHost">
        · <span translate="no">{{ sourceHost }}</span></template
      >
    </span>
  </RouterLink>
  <a
    v-else-if="externalHref"
    :href="externalHref"
    target="_blank"
    rel="noopener noreferrer"
    referrerpolicy="no-referrer"
    :class="linkClass"
  >
    <ExternalLink aria-hidden="true" class="size-3.5 shrink-0" />
    <span class="truncate">
      Source page<template v-if="sourceHost">
        · <span translate="no">{{ sourceHost }}</span></template
      >
    </span>
    <span class="sr-only">(opens in a new tab)</span>
  </a>
</template>
