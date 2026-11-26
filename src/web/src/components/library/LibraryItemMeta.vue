<script setup lang="ts">
import { Archive, Star, Waves } from '@lucide/vue'
import { Badge } from '@/components/ui/badge'
import type { LibraryItem } from '@/lib/libraryApi'
import { formatLibraryDate } from '@/lib/libraryItemText'

defineProps<{ item: LibraryItem }>()
</script>

<template>
  <div class="flex flex-wrap items-center gap-x-2 gap-y-1 text-xs text-muted-foreground">
    <Badge :variant="item.tier === 'Vault' ? 'secondary' : 'outline'">
      <Archive v-if="item.tier === 'Vault'" aria-hidden="true" />
      <Waves v-else aria-hidden="true" />
      {{ item.tier }}
    </Badge>
    <span v-if="item.isFavorite" class="inline-flex items-center gap-1 text-foreground">
      <Star aria-hidden="true" class="size-3 fill-current" />
      Favorite
    </span>
    <span v-if="item.domain" class="min-w-0 truncate" translate="no">{{ item.domain }}</span>
    <span>
      Saved <time :datetime="item.capturedAt">{{ formatLibraryDate(item.capturedAt) }}</time>
    </span>
    <span v-if="item.expiresAt">
      Expires <time :datetime="item.expiresAt">{{ formatLibraryDate(item.expiresAt) }}</time>
    </span>
  </div>
</template>
