<script setup lang="ts">
import { RouterLink, useRouter } from 'vue-router'
import AuthPanel from '@/components/AuthPanel.vue'
import PasskeyRegistration from '@/components/security/PasskeyRegistration.vue'
import TotpEnrollment from '@/components/security/TotpEnrollment.vue'
import SignOutButton from '@/components/SignOutButton.vue'
import { Separator } from '@/components/ui/separator'

const router = useRouter()

/** Sends the owner to sign in again and brings them back here afterwards. */
function returnToSignIn() {
  return router.replace({ name: 'login', query: { next: '/security' } })
}
</script>

<template>
  <AuthPanel
    wide
    title="Sign-in security"
    description="Add a passkey or an authenticator app to protect the owner account."
  >
    <div class="flex flex-col gap-6">
      <TotpEnrollment @session-ended="returnToSignIn" />
      <Separator />
      <PasskeyRegistration @session-ended="returnToSignIn" />
      <Separator />
      <p class="text-sm text-pretty text-muted-foreground">
        Violet can’t list or remove registered passkeys, or turn authenticator codes off, from this
        page yet. Keep your authenticator or a registered passkey available so you can always sign
        in.
      </p>
    </div>

    <template #footer>
      <RouterLink
        :to="{ name: 'home' }"
        class="font-medium underline underline-offset-4 hover:text-primary"
      >
        Back to Violet
      </RouterLink>
      <SignOutButton class="ms-auto" />
    </template>
  </AuthPanel>
</template>
