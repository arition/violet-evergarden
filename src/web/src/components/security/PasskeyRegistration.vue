<script setup lang="ts">
import { KeyRound } from '@lucide/vue'
import { AnimatePresence, motion } from 'motion-v'
import { onBeforeUnmount, shallowRef } from 'vue'
import PasswordInput from '@/components/PasswordInput.vue'
import { Alert, AlertDescription } from '@/components/ui/alert'
import { Button } from '@/components/ui/button'
import { Field, FieldDescription, FieldGroup, FieldLabel } from '@/components/ui/field'
import { Input } from '@/components/ui/input'
import { callAuthApi, describeAuthFailure, unreachableMessage } from '@/lib/authApi'
import { vFocusOnMount } from '@/lib/focus'
import { stepMotion, stepTransition } from '@/lib/motion'
import { confirmOwnerSessionOrEnd } from '@/lib/ownerSession'
import { createPasskey, describePasskeyPromptError, isPasskeySupported } from '@/lib/passkeys'

/** Most passkeys the backend stores for the owner. */
const maxPasskeys = 16

const emit = defineEmits<{
  /** The browser session ended while registering; the parent should send the owner to sign in. */
  sessionEnded: []
}>()

const canCreatePasskey = isPasskeySupported()
const isAdded = shallowRef(false)
const password = shallowRef('')
const totpCode = shallowRef('')
const errorMessage = shallowRef('')
const isSubmitting = shallowRef(false)

/**
 * Re-checks the password (and authenticator code when it is on), asks the browser to create a
 * discoverable passkey, and saves it.
 */
async function addPasskey() {
  if (isSubmitting.value) {
    return
  }
  errorMessage.value = ''
  isSubmitting.value = true
  try {
    const options = await callAuthApi<PublicKeyCredentialCreationOptionsJSON>(
      '/api/auth/passkey/register/options',
      { json: { password: password.value, totpCode: totpCode.value.trim() || undefined } },
    )
    // The server has now checked, and for TOTP consumed, these values.
    password.value = ''
    totpCode.value = ''
    if (options.status !== 200 || options.body === null) {
      await describeOptionsFailure(options)
      return
    }
    let credential
    try {
      credential = await createPasskey(options.body)
    } catch (error) {
      errorMessage.value = describePasskeyPromptError(error)
      return
    }
    const verification = await callAuthApi('/api/auth/passkey/register/verify', {
      json: credential,
    })
    if (verification.status === 204) {
      isAdded.value = true
      return
    }
    await forgetUnsavedPasskey(options.body.rp.id, credential.id)
    if (
      verification.status !== 401 ||
      (await confirmOwnerSessionOrEnd(() => emit('sessionEnded')))
    ) {
      errorMessage.value =
        'Violet couldn’t save that passkey. Enter your password to try again; you may need to delete the unused passkey from your authenticator.'
    }
  } catch {
    errorMessage.value = unreachableMessage
  } finally {
    isSubmitting.value = false
  }
}

/** Explains why the server would not start a registration. */
async function describeOptionsFailure(options: Awaited<ReturnType<typeof callAuthApi>>) {
  if (options.status === 409) {
    errorMessage.value = `Violet already has ${maxPasskeys} passkeys, the most it can store.`
  } else if (options.status === 401) {
    if (await confirmOwnerSessionOrEnd(() => emit('sessionEnded'))) {
      errorMessage.value =
        'That password or authenticator code didn’t work. If authenticator codes are on, wait for a new code.'
    }
  } else {
    errorMessage.value = describeAuthFailure(options)
  }
}

/**
 * Tells the passkey provider that the server did not keep this credential, so it can drop it.
 * Browsers without the Signal API skip this step.
 */
async function forgetUnsavedPasskey(rpId: string | undefined, credentialId: string) {
  if (typeof PublicKeyCredential.signalUnknownCredential !== 'function' || rpId === undefined) {
    return
  }
  try {
    await PublicKeyCredential.signalUnknownCredential({ rpId, credentialId })
  } catch {
    // The signal is a cleanup hint; registration has already failed either way.
  }
}

onBeforeUnmount(() => {
  password.value = ''
  totpCode.value = ''
})
</script>

<template>
  <section aria-labelledby="passkey-heading" class="flex flex-col gap-4">
    <div class="flex flex-col gap-1">
      <h2 id="passkey-heading" class="font-semibold">Passkeys</h2>
      <p class="text-sm text-pretty text-muted-foreground">
        Sign in with your device’s screen lock or a security key instead of your password. You can
        register up to {{ maxPasskeys }}.
      </p>
    </div>

    <Alert v-if="!canCreatePasskey">
      <AlertDescription>This browser can’t create passkeys on this page.</AlertDescription>
    </Alert>

    <template v-else>
      <Alert v-if="errorMessage" variant="destructive">
        <AlertDescription>{{ errorMessage }}</AlertDescription>
      </Alert>

      <AnimatePresence mode="wait" :initial="false">
        <motion.form
          v-if="!isAdded"
          key="form"
          v-bind="stepMotion"
          :transition="stepTransition"
          method="post"
          aria-labelledby="passkey-heading"
          class="flex flex-col gap-4"
          @submit.prevent="addPasskey"
        >
          <input type="text" name="username" autocomplete="username" value="owner" hidden />
          <FieldGroup class="gap-4">
            <Field>
              <FieldLabel for="passkey-password">Current password</FieldLabel>
              <PasswordInput
                id="passkey-password"
                v-model="password"
                name="password"
                autocomplete="current-password"
                required
              />
            </Field>
            <Field>
              <FieldLabel for="passkey-totp-code">Authenticator code</FieldLabel>
              <FieldDescription id="passkey-totp-code-hint">
                Needed only if authenticator codes are on.
              </FieldDescription>
              <Input
                id="passkey-totp-code"
                v-model="totpCode"
                name="totp-code"
                type="text"
                inputmode="numeric"
                autocomplete="one-time-code"
                autocorrect="off"
                autocapitalize="none"
                spellcheck="false"
                pattern="\d{6}"
                maxlength="6"
                enterkeyhint="done"
                aria-describedby="passkey-totp-code-hint"
                class="h-10 font-mono tracking-[0.35em]"
              />
            </Field>
          </FieldGroup>
          <Button type="submit" class="h-10 self-start" :disabled="isSubmitting">
            <KeyRound aria-hidden="true" />
            {{ isSubmitting ? 'Waiting for passkey…' : 'Add a passkey' }}
          </Button>
        </motion.form>

        <motion.div
          v-else
          key="added"
          v-bind="stepMotion"
          :transition="stepTransition"
          class="flex flex-col items-start gap-3"
        >
          <p
            v-focus-on-mount
            role="status"
            tabindex="-1"
            class="text-sm font-medium outline-none focus-visible:rounded-sm focus-visible:ring-2 focus-visible:ring-ring"
          >
            Passkey added. You can use it the next time you sign in.
          </p>
          <Button type="button" variant="outline" @click="isAdded = false">
            Add another passkey
          </Button>
        </motion.div>
      </AnimatePresence>
    </template>
  </section>
</template>
