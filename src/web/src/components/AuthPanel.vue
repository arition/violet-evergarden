<script setup lang="ts">
import { ShieldAlert } from '@lucide/vue'
import { Alert, AlertDescription, AlertTitle } from '@/components/ui/alert'
import { Card, CardContent, CardDescription, CardFooter, CardHeader } from '@/components/ui/card'

/** Props for the frame shared by sign-in, setup, pairing and security screens. */
interface AuthPanelProps {
  title: string
  description?: string
  /** Gives the card more room for screens with several sections. */
  wide?: boolean
}

defineProps<AuthPanelProps>()

// Passkeys, the clipboard and the backend's cookies all require HTTPS or localhost.
const isSecureContext = window.isSecureContext
</script>

<template>
  <main
    class="flex min-h-dvh flex-col items-center justify-center gap-6 bg-[radial-gradient(ellipse_at_top,var(--color-violet-100),transparent_65%)] p-6 dark:bg-[radial-gradient(ellipse_at_top,var(--color-violet-950),transparent_65%)]"
  >
    <p translate="no" class="text-xs font-medium tracking-[0.3em] text-muted-foreground uppercase">
      Violet Evergarden
    </p>
    <Card :class="['w-full', wide ? 'max-w-xl' : 'max-w-sm']">
      <CardHeader>
        <h1
          id="auth-panel-heading"
          tabindex="-1"
          class="text-xl font-semibold tracking-tight text-balance outline-none focus-visible:rounded-sm focus-visible:ring-2 focus-visible:ring-ring"
        >
          {{ title }}
        </h1>
        <CardDescription v-if="description" id="auth-panel-description" class="text-pretty">
          {{ description }}
        </CardDescription>
      </CardHeader>
      <CardContent>
        <slot v-if="isSecureContext" />
        <Alert v-else variant="destructive">
          <ShieldAlert aria-hidden="true" />
          <AlertTitle>A secure connection is required</AlertTitle>
          <AlertDescription>
            Open Violet over HTTPS at its configured address. Sign-in and pairing are turned off on
            insecure pages.
          </AlertDescription>
        </Alert>
      </CardContent>
      <CardFooter v-if="$slots.footer" class="flex-wrap gap-x-4 gap-y-2 text-sm">
        <slot name="footer" />
      </CardFooter>
    </Card>
  </main>
</template>
