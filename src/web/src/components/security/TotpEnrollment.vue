<script setup lang="ts">
import { AnimatePresence, motion } from 'motion-v'
import { computed, onBeforeUnmount, shallowRef } from 'vue'
import CopyableValue from '@/components/CopyableValue.vue'
import PasswordInput from '@/components/PasswordInput.vue'
import { Alert, AlertDescription } from '@/components/ui/alert'
import { Button } from '@/components/ui/button'
import { Field, FieldDescription, FieldLabel } from '@/components/ui/field'
import { Input } from '@/components/ui/input'
import { callAuthApi, describeAuthFailure, unreachableMessage } from '@/lib/authApi'
import { vFocusOnMount } from '@/lib/focus'
import { stepMotion, stepTransition } from '@/lib/motion'
import { confirmOwnerSessionOrEnd } from '@/lib/ownerSession'

/** Where TOTP enrollment stands for the owner on this screen. */
type TotpEnrollmentStep = 'password' | 'confirm' | 'enabled' | 'already-enabled'

const emit = defineEmits<{
  /** The browser session ended while enrolling; the parent should send the owner to sign in. */
  sessionEnded: []
}>()

const step = shallowRef<TotpEnrollmentStep>('password')
const password = shallowRef('')
const code = shallowRef('')
const secret = shallowRef('')
const errorMessage = shallowRef('')
const isSubmitting = shallowRef(false)

/** Standard key URI that authenticator apps accept, using the backend's TOTP parameters. */
const keyUri = computed(
  () =>
    `otpauth://totp/Violet%20Evergarden:owner?secret=${secret.value}` +
    '&issuer=Violet%20Evergarden&algorithm=SHA1&digits=6&period=30',
)

/** Runs one enrollment request, guarding against double submission and network failure. */
async function runEnrollmentStep(action: () => Promise<void>) {
  if (isSubmitting.value) {
    return
  }
  errorMessage.value = ''
  isSubmitting.value = true
  try {
    await action()
  } catch {
    errorMessage.value = unreachableMessage
  } finally {
    isSubmitting.value = false
  }
}

/** Confirms the password and receives a new secret, shown only on this screen. */
function startEnrollment() {
  return runEnrollmentStep(async () => {
    const response = await callAuthApi<{ secret?: string }>('/api/auth/totp/start', {
      json: { password: password.value },
    })
    if (response.status === 200 && typeof response.body?.secret === 'string') {
      password.value = ''
      secret.value = response.body.secret
      step.value = 'confirm'
    } else if (response.status === 409) {
      password.value = ''
      step.value = 'already-enabled'
    } else if (response.status === 401) {
      if (await confirmOwnerSessionOrEnd(() => emit('sessionEnded'))) {
        errorMessage.value = 'That password didn’t work.'
      }
    } else {
      errorMessage.value = describeAuthFailure(response)
    }
  })
}

/** Turns TOTP on after a code from the authenticator proves it holds the new secret. */
function confirmEnrollment() {
  return runEnrollmentStep(async () => {
    const response = await callAuthApi('/api/auth/totp/confirm', { json: { code: code.value } })
    if (response.status === 204) {
      clearSecret()
      step.value = 'enabled'
    } else if (response.status === 409) {
      clearSecret()
      step.value = 'already-enabled'
    } else if (response.status === 401) {
      // The server discards the pending secret after one attempt, so start again with a new key.
      clearSecret()
      step.value = 'password'
      if (await confirmOwnerSessionOrEnd(() => emit('sessionEnded'))) {
        errorMessage.value =
          'That code didn’t match, so this key was discarded. Remove it from your authenticator, then enter your password to get a new key.'
      }
    } else {
      errorMessage.value = describeAuthFailure(response)
    }
  })
}

/** Forgets the pending secret and code. */
function clearSecret() {
  secret.value = ''
  code.value = ''
}

onBeforeUnmount(() => {
  clearSecret()
  password.value = ''
})
</script>

<template>
  <section aria-labelledby="totp-heading" class="flex flex-col gap-4">
    <div class="flex flex-col gap-1">
      <h2 id="totp-heading" class="font-semibold">Authenticator app</h2>
      <p class="text-sm text-pretty text-muted-foreground">
        Ask for a 6-digit code after your password. Passkey sign-in does not need a code.
      </p>
    </div>

    <Alert v-if="errorMessage" variant="destructive">
      <AlertDescription>{{ errorMessage }}</AlertDescription>
    </Alert>

    <AnimatePresence mode="wait" :initial="false">
      <motion.form
        v-if="step === 'password'"
        key="password"
        v-bind="stepMotion"
        :transition="stepTransition"
        method="post"
        aria-labelledby="totp-heading"
        class="flex flex-col gap-4"
        @submit.prevent="startEnrollment"
      >
        <input type="text" name="username" autocomplete="username" value="owner" hidden />
        <Field>
          <FieldLabel for="totp-password">Current password</FieldLabel>
          <PasswordInput
            id="totp-password"
            v-model="password"
            name="password"
            autocomplete="current-password"
            required
          />
        </Field>
        <Button type="submit" class="h-10 self-start" :disabled="isSubmitting">
          {{ isSubmitting ? 'Checking…' : 'Set up authenticator' }}
        </Button>
      </motion.form>

      <motion.form
        v-else-if="step === 'confirm'"
        key="confirm"
        v-bind="stepMotion"
        :transition="stepTransition"
        method="post"
        aria-labelledby="totp-heading"
        class="flex flex-col gap-4"
        @submit.prevent="confirmEnrollment"
      >
        <p class="text-sm text-pretty">
          Add this key to your authenticator app as a time-based key with 6 digits. Violet shows it
          only now; it disappears when you leave this page.
        </p>
        <CopyableValue label="Setup key" :value="secret" />
        <CopyableValue label="Key URI" :value="keyUri" />
        <Field>
          <FieldLabel for="totp-confirm-code">Code from your authenticator</FieldLabel>
          <FieldDescription id="totp-confirm-code-hint">
            Enter the current 6-digit code. You get one try with this key.
          </FieldDescription>
          <Input
            id="totp-confirm-code"
            v-model="code"
            v-focus-on-mount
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
            aria-describedby="totp-confirm-code-hint"
            class="h-10 font-mono tracking-[0.35em]"
            required
          />
        </Field>
        <Button type="submit" class="h-10 self-start" :disabled="isSubmitting">
          {{ isSubmitting ? 'Turning on…' : 'Turn on authenticator codes' }}
        </Button>
      </motion.form>

      <motion.p
        v-else
        key="done"
        v-focus-on-mount
        v-bind="stepMotion"
        :transition="stepTransition"
        role="status"
        tabindex="-1"
        class="text-sm font-medium outline-none focus-visible:rounded-sm focus-visible:ring-2 focus-visible:ring-ring"
      >
        {{
          step === 'enabled'
            ? 'Authenticator codes are on. Wait for a new code before your next sign-in.'
            : 'Authenticator codes are already on for this account.'
        }}
      </motion.p>
    </AnimatePresence>
  </section>
</template>
