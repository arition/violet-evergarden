<script setup lang="ts">
import {
  Archive,
  FileText,
  Images,
  Layers,
  LayoutDashboard,
  Newspaper,
  Shapes,
  Star,
  Waves,
} from '@lucide/vue'
import type { Component } from 'vue'
import { useId } from 'vue'
import { ToggleGroup, ToggleGroupItem } from '@/components/ui/toggle-group'
import { libraryLayouts, libraryMedia, libraryTiers } from '@/lib/libraryView'
import type { LibraryView } from '@/lib/libraryView'

defineProps<{ view: LibraryView }>()

const emit = defineEmits<{
  /** Asks for a new view. The parent writes it to the address bar. */
  change: [patch: Partial<LibraryView>]
}>()

const tierIcons: Record<(typeof libraryTiers)[number], Component> = {
  All: Layers,
  Vault: Archive,
  Stream: Waves,
  Favorites: Star,
}
const mediaIcons: Record<(typeof libraryMedia)[number], Component> = {
  Everything: Shapes,
  Webpages: FileText,
  Images,
}
const layoutLabels: Record<(typeof libraryLayouts)[number], { label: string; icon: Component }> = {
  gallery: { label: 'Gallery', icon: LayoutDashboard },
  editorial: { label: 'Editorial', icon: Newspaper },
}

/** Fills the selected option so it stands out from the outlined ones by more than a tint. */
const selectedOptionClass =
  'aria-pressed:bg-primary aria-pressed:text-primary-foreground aria-pressed:hover:bg-primary/90 aria-pressed:hover:text-primary-foreground'

const tierLabelId = useId()
const mediaLabelId = useId()
const layoutLabelId = useId()

/**
 * Applies a selection from a single-choice toggle group. Pressing the active toggle again sends
 * an empty value, which is ignored so one option always stays selected.
 */
function select<K extends 'tier' | 'media' | 'layout'>(
  key: K,
  options: readonly LibraryView[K][],
  value: unknown,
) {
  const option = options.find((candidate) => candidate === value)
  if (option !== undefined) {
    emit('change', { [key]: option } as Partial<LibraryView>)
  }
}
</script>

<template>
  <div class="flex flex-wrap items-end gap-x-6 gap-y-3">
    <div class="flex flex-col gap-1.5">
      <span :id="tierLabelId" class="text-xs font-medium text-muted-foreground">Tier</span>
      <ToggleGroup
        type="single"
        variant="outline"
        :aria-labelledby="tierLabelId"
        :model-value="view.tier"
        @update:model-value="select('tier', libraryTiers, $event)"
      >
        <ToggleGroupItem
          v-for="tier in libraryTiers"
          :key="tier"
          :value="tier"
          :class="selectedOptionClass"
        >
          <component :is="tierIcons[tier]" aria-hidden="true" class="max-sm:hidden" />
          {{ tier }}
        </ToggleGroupItem>
      </ToggleGroup>
    </div>
    <div class="flex flex-col gap-1.5">
      <span :id="mediaLabelId" class="text-xs font-medium text-muted-foreground">Media</span>
      <ToggleGroup
        type="single"
        variant="outline"
        :aria-labelledby="mediaLabelId"
        :model-value="view.media"
        @update:model-value="select('media', libraryMedia, $event)"
      >
        <ToggleGroupItem
          v-for="media in libraryMedia"
          :key="media"
          :value="media"
          :class="selectedOptionClass"
        >
          <component :is="mediaIcons[media]" aria-hidden="true" class="max-sm:hidden" />
          {{ media }}
        </ToggleGroupItem>
      </ToggleGroup>
    </div>
    <div class="flex flex-col gap-1.5 sm:ms-auto">
      <span :id="layoutLabelId" class="text-xs font-medium text-muted-foreground">Layout</span>
      <ToggleGroup
        type="single"
        variant="outline"
        :aria-labelledby="layoutLabelId"
        :model-value="view.layout"
        @update:model-value="select('layout', libraryLayouts, $event)"
      >
        <ToggleGroupItem
          v-for="layout in libraryLayouts"
          :key="layout"
          :value="layout"
          :class="selectedOptionClass"
        >
          <component :is="layoutLabels[layout].icon" aria-hidden="true" />
          {{ layoutLabels[layout].label }}
        </ToggleGroupItem>
      </ToggleGroup>
    </div>
  </div>
</template>
