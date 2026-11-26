<script setup lang="ts">
import { LogOut } from '@lucide/vue'
import { shallowRef } from 'vue'
import { useRouter } from 'vue-router'
import { Button } from '@/components/ui/button'
import { signOutOwner } from '@/lib/ownerSession'

const router = useRouter()
const isSigningOut = shallowRef(false)
const errorMessage = shallowRef('')

/** Ends this browser's session and returns to the sign-in screen. */
async function signOut() {
  if (isSigningOut.value) {
    return
  }
  errorMessage.value = ''
  isSigningOut.value = true
  try {
    if (await signOutOwner()) {
      await router.replace({ name: 'login' })
    } else {
      errorMessage.value = 'Violet couldn’t sign you out. Try again.'
    }
  } finally {
    isSigningOut.value = false
  }
}
</script>

<template>
  <div class="flex items-center gap-3">
    <Button type="button" variant="outline" :disabled="isSigningOut" @click="signOut">
      <LogOut aria-hidden="true" />
      {{ isSigningOut ? 'Signing out…' : 'Sign out' }}
    </Button>
    <p v-if="errorMessage" role="alert" class="text-sm text-destructive">{{ errorMessage }}</p>
  </div>
</template>
