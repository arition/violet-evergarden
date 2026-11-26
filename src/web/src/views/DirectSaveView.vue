<script setup lang="ts">
import { ArrowLeft } from '@lucide/vue'
import { computed } from 'vue'
import { RouterLink, useRouter } from 'vue-router'
import SaveImageForm from '@/components/save/SaveImageForm.vue'
import SaveUrlForm from '@/components/save/SaveUrlForm.vue'
import WorkspaceHeader from '@/components/WorkspaceHeader.vue'
import { readLibraryReturnPath } from '@/lib/libraryView'

const router = useRouter()
const backTarget = computed(() => readLibraryReturnPath())

/** Sends the owner to sign in again and brings them back here afterwards. */
function returnToSignIn() {
  return router.replace({ name: 'login', query: { next: '/save' } })
}
</script>

<template>
  <div class="flex min-h-dvh flex-col">
    <WorkspaceHeader />
    <main class="mx-auto flex w-full max-w-3xl min-w-0 flex-col gap-6 px-4 py-6 lg:px-8">
      <RouterLink
        :to="backTarget"
        class="inline-flex items-center gap-1.5 self-start rounded-sm text-sm font-medium text-muted-foreground hover:text-foreground focus-visible:ring-2 focus-visible:ring-ring focus-visible:outline-none"
      >
        <ArrowLeft aria-hidden="true" class="size-4" />
        Back to Library
      </RouterLink>
      <div class="flex flex-col gap-2">
        <h1
          tabindex="-1"
          class="text-2xl font-semibold tracking-tight outline-none focus-visible:rounded-sm focus-visible:ring-2 focus-visible:ring-ring"
        >
          Save to Vault
        </h1>
        <p class="text-sm text-pretty text-muted-foreground">
          Vault keeps what you save here permanently. Saving a page that is already in Stream moves
          it to Vault.
        </p>
      </div>
      <SaveUrlForm @session-ended="returnToSignIn" />
      <SaveImageForm @session-ended="returnToSignIn" />
    </main>
  </div>
</template>
