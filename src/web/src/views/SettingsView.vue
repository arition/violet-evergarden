<script setup lang="ts">
import { ArrowLeft } from '@lucide/vue'
import { computed } from 'vue'
import { RouterLink, useRouter } from 'vue-router'
import CaptureSettingsForm from '@/components/settings/CaptureSettingsForm.vue'
import PairedDeviceList from '@/components/settings/PairedDeviceList.vue'
import ProviderSettingsForm from '@/components/settings/ProviderSettingsForm.vue'
import TelegramBotSettingsForm from '@/components/settings/TelegramBotSettingsForm.vue'
import WorkspaceHeader from '@/components/WorkspaceHeader.vue'
import { readLibraryReturnPath } from '@/lib/libraryView'
import { Separator } from '@/components/ui/separator'

const router = useRouter()
const backTarget = computed(() => readLibraryReturnPath())

/** Sends the owner to sign in again and brings them back here afterwards. */
function returnToSignIn() {
  return router.replace({ name: 'login', query: { next: '/settings' } })
}
</script>

<template>
  <div class="flex min-h-dvh flex-col">
    <WorkspaceHeader />
    <main class="mx-auto flex w-full max-w-3xl min-w-0 flex-col gap-8 px-4 py-6 lg:px-8">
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
          Settings
        </h1>
        <p class="text-sm text-pretty text-muted-foreground">
          Passkeys and authenticator codes are on the
          <RouterLink
            :to="{ name: 'security' }"
            class="font-medium text-foreground underline underline-offset-4 hover:text-primary"
          >
            sign-in security page</RouterLink
          >.
        </p>
      </div>
      <CaptureSettingsForm @session-ended="returnToSignIn" />
      <Separator />
      <ProviderSettingsForm @session-ended="returnToSignIn" />
      <Separator />
      <TelegramBotSettingsForm @session-ended="returnToSignIn" />
      <Separator />
      <PairedDeviceList @session-ended="returnToSignIn" />
    </main>
  </div>
</template>
