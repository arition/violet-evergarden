<script setup lang="ts">
import { Archive, Waves } from '@lucide/vue'
import { Badge } from '@/components/ui/badge'
import type { LibraryItemSummary } from '@/lib/libraryApi'

defineProps<{ tier: LibraryItemSummary['tier'] }>()
</script>

<template>
  <Badge :variant="tier === 'Vault' ? 'secondary' : 'outline'">
    <Archive v-if="tier === 'Vault'" aria-hidden="true" />
    <Waves v-else aria-hidden="true" />
    {{ tier }}
  </Badge>
</template>
