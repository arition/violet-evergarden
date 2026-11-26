<script setup lang="ts">
import { Archive, Settings, ShieldCheck } from '@lucide/vue'
import { RouterLink } from 'vue-router'
import SignOutButton from '@/components/SignOutButton.vue'
import { Button } from '@/components/ui/button'
</script>

<template>
  <!-- The bar across the top of signed-in screens: the app name and account links. -->
  <header class="flex flex-wrap items-center gap-3 border-b px-4 py-3 lg:px-6">
    <p class="font-semibold tracking-tight" translate="no">
      <RouterLink
        :to="{ name: 'home' }"
        class="rounded-sm hover:text-primary focus-visible:ring-2 focus-visible:ring-ring focus-visible:outline-none"
      >
        Violet Evergarden
      </RouterLink>
    </p>
    <nav aria-label="Account" class="ms-auto flex flex-wrap items-center gap-2">
      <Button as-child variant="ghost">
        <RouterLink :to="{ name: 'save' }">
          <Archive aria-hidden="true" />
          Save to Vault
        </RouterLink>
      </Button>
      <Button as-child variant="ghost">
        <RouterLink :to="{ name: 'settings' }">
          <Settings aria-hidden="true" />
          Settings
        </RouterLink>
      </Button>
      <Button as-child variant="ghost">
        <RouterLink :to="{ name: 'security' }">
          <ShieldCheck aria-hidden="true" />
          Sign-in security
        </RouterLink>
      </Button>
      <SignOutButton />
    </nav>
  </header>
</template>
