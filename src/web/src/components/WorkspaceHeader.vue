<script setup lang="ts">
import { ShieldCheck } from '@lucide/vue'
import { RouterLink } from 'vue-router'
import SignOutButton from '@/components/SignOutButton.vue'
import { Button } from '@/components/ui/button'
</script>

<template>
  <!-- The bar across the top of signed-in screens: the app name and account links. -->
  <header class="flex flex-wrap items-center gap-3 border-b px-4 py-3 lg:px-6">
    <p class="font-semibold tracking-tight" translate="no">Violet Evergarden</p>
    <nav aria-label="Account" class="ms-auto flex flex-wrap items-center gap-2">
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
