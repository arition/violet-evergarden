<script setup lang="ts">
import { Folder, Hash, LibraryBig } from '@lucide/vue'
import type { Component } from 'vue'
import { computed } from 'vue'
import { RouterLink } from 'vue-router'
import type { RouteLocationRaw } from 'vue-router'
import { Button } from '@/components/ui/button'
import { Skeleton } from '@/components/ui/skeleton'
import type { LibraryFacet, LibraryFacets } from '@/lib/libraryApi'
import { toLibraryQuery } from '@/lib/libraryView'
import type { LibraryView } from '@/lib/libraryView'

const props = defineProps<{
  view: LibraryView
  facets: LibraryFacets | null
  status: 'loading' | 'ready' | 'error'
}>()

defineEmits<{ retry: [] }>()

/** Keeps the tier, media and layout, and switches only the collection or tag. */
function buildScopeRoute(scope: Pick<LibraryView, 'collectionId' | 'tagId'>): RouteLocationRaw {
  return { name: 'home', query: toLibraryQuery({ ...props.view, ...scope }) }
}

/** One section of facet links, in display order. */
interface FacetSection {
  title: string
  icon: Component
  emptyText: string
  facets: LibraryFacet[]
  isCurrent: (facet: LibraryFacet) => boolean
  routeFor: (facet: LibraryFacet) => RouteLocationRaw
}

const facetSections = computed<FacetSection[]>(() =>
  props.facets === null
    ? []
    : [
        {
          title: 'Collections',
          icon: Folder,
          emptyText: 'No collections yet.',
          facets: props.facets.collections,
          isCurrent: (facet) => props.view.collectionId === facet.id,
          routeFor: (facet) => buildScopeRoute({ collectionId: facet.id, tagId: null }),
        },
        {
          title: 'Tags',
          icon: Hash,
          emptyText: 'No tags yet.',
          facets: props.facets.tags,
          isCurrent: (facet) => props.view.tagId === facet.id,
          routeFor: (facet) => buildScopeRoute({ collectionId: null, tagId: facet.id }),
        },
      ],
)

const linkClass =
  'flex min-h-8 items-center gap-2 rounded-md px-2 py-1.5 text-sm text-sidebar-foreground hover:bg-sidebar-accent hover:text-sidebar-accent-foreground focus-visible:ring-2 focus-visible:ring-sidebar-ring focus-visible:outline-none aria-[current=page]:bg-sidebar-accent aria-[current=page]:font-medium aria-[current=page]:text-sidebar-accent-foreground'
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

    <div v-if="status === 'loading'" class="flex flex-col gap-2" aria-hidden="true">
      <Skeleton v-for="row in 5" :key="row" class="h-6 w-full motion-reduce:animate-none" />
    </div>
    <div v-else-if="status === 'error' || facets === null" class="flex flex-col items-start gap-2">
      <p class="text-sm text-muted-foreground">Collections and tags couldn’t load.</p>
      <Button type="button" variant="outline" size="sm" @click="$emit('retry')">Try Again</Button>
    </div>
    <template v-else>
      <section v-for="section in facetSections" :key="section.title" class="flex flex-col gap-1.5">
        <h2 class="px-2 text-xs font-medium text-muted-foreground">{{ section.title }}</h2>
        <p v-if="section.facets.length === 0" class="px-2 text-sm text-muted-foreground">
          {{ section.emptyText }}
        </p>
        <ul v-else class="flex flex-col gap-0.5">
          <li v-for="facet in section.facets" :key="facet.id">
            <RouterLink v-slot="{ href, navigate }" :to="section.routeFor(facet)" custom>
              <a
                :href="href"
                :class="linkClass"
                :aria-current="section.isCurrent(facet) ? 'page' : undefined"
                @click="navigate"
              >
                <component :is="section.icon" aria-hidden="true" class="size-4 shrink-0" />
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
  </nav>
</template>
