<script setup lang="ts">
import { onBeforeUnmount, shallowRef } from 'vue'
import { RouterLink, useRouter } from 'vue-router'
import AuthPanel from '@/components/AuthPanel.vue'
import PasswordInput from '@/components/PasswordInput.vue'
import { Alert, AlertDescription } from '@/components/ui/alert'
import { Button } from '@/components/ui/button'
import { Field, FieldDescription, FieldGroup, FieldLabel } from '@/components/ui/field'
import { callAuthApi, describeAuthFailure, unreachableMessage } from '@/lib/authApi'
import { markOwnerSignedIn } from '@/lib/ownerSession'

/** Minimum owner password length the backend accepts during setup. */
const minimumPasswordLength = 15

const router = useRouter()

const setupToken = shallowRef('')
const password = shallowRef('')
const errorMessage = shallowRef('')
const isSubmitting = shallowRef(false)

/**
 * Creates the owner account. The setup token goes only in the `X-Violet-Setup-Token` header,
 * never in the URL or browser storage.
 */
async function createOwner() {
  if (isSubmitting.value) {
    return
  }
  errorMessage.value = ''
  isSubmitting.value = true
  try {
    const response = await callAuthApi('/api/auth/setup', {
      json: { password: password.value },
      headers: { 'X-Violet-Setup-Token': setupToken.value.trim() },
    })
    if (response.status === 204) {
      setupToken.value = ''
      password.value = ''
      markOwnerSignedIn()
      await router.replace({ name: 'security' })
      return
    }
    errorMessage.value = describeSetupFailure(response)
  } catch {
    errorMessage.value = unreachableMessage
  } finally {
    isSubmitting.value = false
  }
}

/** Explains a refused setup. The backend uses `403` for a wrong token and for finished setup. */
function describeSetupFailure(response: Awaited<ReturnType<typeof callAuthApi>>): string {
  if (response.status === 400) {
    return `Use a password of at least ${minimumPasswordLength} characters.`
  }
  if (response.status === 403) {
    return 'Setup was refused. Check the setup token and use HTTPS. If the owner account already exists, sign in instead.'
  }
  return describeAuthFailure(response)
}

onBeforeUnmount(() => {
  setupToken.value = ''
  password.value = ''
})
</script>

<template>
  <AuthPanel
    title="Set up Violet"
    description="Create the owner account for this server. Setup works once; after that, this page stops accepting requests."
  >
    <div class="flex flex-col gap-6">
      <Alert v-if="errorMessage" variant="destructive">
        <AlertDescription>{{ errorMessage }}</AlertDescription>
      </Alert>

      <form method="post" class="flex flex-col gap-6" @submit.prevent="createOwner">
        <!-- Lets password managers file the new password under the single owner account. -->
        <input type="text" name="username" autocomplete="username" value="owner" hidden />
        <FieldGroup>
          <Field>
            <FieldLabel for="setup-token">Setup token</FieldLabel>
            <FieldDescription id="setup-token-hint">
              The 64-character hexadecimal token set as
              <code translate="no" class="font-mono text-xs">OwnerBootstrap__SetupToken</code> on
              the server.
            </FieldDescription>
            <PasswordInput
              id="setup-token"
              v-model="setupToken"
              value-name="setup token"
              name="setup-token"
              autocomplete="off"
              autocapitalize="none"
              autocorrect="off"
              spellcheck="false"
              pattern="\s*[0-9A-Fa-f]{64}\s*"
              aria-describedby="setup-token-hint"
              required
            />
          </Field>
          <Field>
            <FieldLabel for="new-password">Owner password</FieldLabel>
            <FieldDescription id="new-password-hint">
              At least {{ minimumPasswordLength }} characters. Use a password you don’t use anywhere
              else.
            </FieldDescription>
            <PasswordInput
              id="new-password"
              v-model="password"
              name="new-password"
              autocomplete="new-password"
              :minlength="minimumPasswordLength"
              enterkeyhint="done"
              aria-describedby="new-password-hint"
              required
            />
          </Field>
        </FieldGroup>
        <Button type="submit" size="lg" class="h-10" :disabled="isSubmitting">
          {{ isSubmitting ? 'Creating account…' : 'Create owner account' }}
        </Button>
      </form>
    </div>

    <template #footer>
      <span class="text-muted-foreground">Already set up?</span>
      <RouterLink
        :to="{ name: 'login' }"
        class="font-medium underline underline-offset-4 hover:text-primary"
      >
        Sign in
      </RouterLink>
    </template>
  </AuthPanel>
</template>
