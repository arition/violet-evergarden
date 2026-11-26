<script setup lang="ts">
import { KeyRound } from '@lucide/vue'
import { AnimatePresence, motion } from 'motion-v'
import { onBeforeUnmount, shallowRef } from 'vue'
import { RouterLink, useRoute, useRouter } from 'vue-router'
import AuthPanel from '@/components/AuthPanel.vue'
import PasswordInput from '@/components/PasswordInput.vue'
import { Alert, AlertDescription } from '@/components/ui/alert'
import { Button } from '@/components/ui/button'
import {
  Field,
  FieldDescription,
  FieldGroup,
  FieldLabel,
  FieldSeparator,
} from '@/components/ui/field'
import { Input } from '@/components/ui/input'
import { callAuthApi, describeAuthFailure, unreachableMessage } from '@/lib/authApi'
import { vFocusOnMount } from '@/lib/focus'
import { stepMotion, stepTransition } from '@/lib/motion'
import { markOwnerSignedIn } from '@/lib/ownerSession'
import { describePasskeyPromptError, getPasskeyAssertion, isPasskeySupported } from '@/lib/passkeys'
import { resolveReturnPath } from '@/router'

/** The password step, or the authenticator code step when TOTP is on. */
type LoginStep = 'password' | 'totp'

const router = useRouter()
const route = useRoute()

const step = shallowRef<LoginStep>('password')
const password = shallowRef('')
const totpCode = shallowRef('')
const errorMessage = shallowRef('')
const isSubmitting = shallowRef(false)
const canUsePasskey = isPasskeySupported()

/** Records the new session and returns to the screen that sent the owner here. */
async function finishSignIn() {
  markOwnerSignedIn()
  await router.replace(resolveReturnPath(router, route.query.next))
}

/** Runs one sign-in request, guarding against double submission and network failure. */
async function runSignInStep(action: () => Promise<void>) {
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

/** Sends the password, then either finishes or asks for the authenticator code. */
function submitPassword() {
  return runSignInStep(async () => {
    const response = await callAuthApi<{ totpRequired?: boolean }>('/api/auth/login', {
      json: { password: password.value },
    })
    if (response.status === 204) {
      password.value = ''
      await finishSignIn()
    } else if (response.status === 202 && response.body?.totpRequired === true) {
      password.value = ''
      step.value = 'totp'
    } else {
      errorMessage.value =
        response.status === 401 ? 'That password didn’t work.' : describeAuthFailure(response)
    }
  })
}

/** Sends the authenticator code. The server allows one try per password check. */
function submitTotpCode() {
  return runSignInStep(async () => {
    const response = await callAuthApi('/api/auth/login/totp', { json: { code: totpCode.value } })
    if (response.status === 204) {
      totpCode.value = ''
      await finishSignIn()
    } else if (response.status === 401) {
      startOver()
      errorMessage.value =
        'That code wasn’t accepted. Enter your password again, then use a new code.'
    } else {
      errorMessage.value = describeAuthFailure(response)
    }
  })
}

/** Returns to the password step and drops any typed code. */
function startOver() {
  totpCode.value = ''
  errorMessage.value = ''
  step.value = 'password'
}

/** Signs in with a discoverable passkey; no password or code is needed. */
function signInWithPasskey() {
  return runSignInStep(async () => {
    const options = await callAuthApi<PublicKeyCredentialRequestOptionsJSON>(
      '/api/auth/passkey/assert/options',
    )
    if (options.status !== 200 || options.body === null) {
      errorMessage.value = describeAuthFailure(options)
      return
    }
    let assertion
    try {
      assertion = await getPasskeyAssertion(options.body)
    } catch (error) {
      errorMessage.value = describePasskeyPromptError(error)
      return
    }
    // The backend answers 401 both for an unknown passkey and for a failed signature, so this
    // screen does not ask the browser to forget the credential.
    const verification = await callAuthApi('/api/auth/passkey/assert/verify', { json: assertion })
    if (verification.status === 204) {
      await finishSignIn()
    } else {
      errorMessage.value =
        verification.status === 401
          ? 'Violet didn’t accept that passkey. Try another passkey or sign in with your password.'
          : describeAuthFailure(verification)
    }
  })
}

onBeforeUnmount(() => {
  password.value = ''
  totpCode.value = ''
})
</script>

<template>
  <AuthPanel
    :title="step === 'password' ? 'Sign in' : 'Enter your authenticator code'"
    :description="
      step === 'password'
        ? 'Sign in as the owner of this Violet server.'
        : 'Your password was accepted. Open your authenticator app for the next step.'
    "
  >
    <div class="flex flex-col gap-6">
      <Alert v-if="errorMessage" variant="destructive">
        <AlertDescription>{{ errorMessage }}</AlertDescription>
      </Alert>

      <AnimatePresence mode="wait" :initial="false">
        <motion.div
          v-if="step === 'password'"
          key="password"
          v-bind="stepMotion"
          :transition="stepTransition"
          class="flex flex-col gap-6"
        >
          <form method="post" class="flex flex-col gap-6" @submit.prevent="submitPassword">
            <!-- Lets password managers file the saved password under the single owner account. -->
            <input type="text" name="username" autocomplete="username" value="owner" hidden />
            <FieldGroup>
              <Field>
                <FieldLabel for="password">Password</FieldLabel>
                <PasswordInput
                  id="password"
                  v-model="password"
                  name="password"
                  autocomplete="current-password"
                  enterkeyhint="go"
                  aria-describedby="auth-panel-description"
                  required
                  autofocus
                />
              </Field>
            </FieldGroup>
            <Button type="submit" size="lg" class="h-10" :disabled="isSubmitting">
              {{ isSubmitting ? 'Signing in…' : 'Sign in' }}
            </Button>
          </form>

          <template v-if="canUsePasskey">
            <FieldSeparator>or</FieldSeparator>
            <Button
              type="button"
              variant="outline"
              size="lg"
              class="h-10"
              :disabled="isSubmitting"
              @click="signInWithPasskey"
            >
              <KeyRound aria-hidden="true" />
              Sign in with a passkey
            </Button>
          </template>
        </motion.div>

        <motion.div
          v-else
          key="totp"
          v-bind="stepMotion"
          :transition="stepTransition"
          class="flex flex-col gap-6"
        >
          <form method="post" class="flex flex-col gap-6" @submit.prevent="submitTotpCode">
            <Field>
              <FieldLabel for="totp-code">Authenticator code</FieldLabel>
              <FieldDescription id="totp-code-hint">
                Enter the 6-digit code shown for Violet.
              </FieldDescription>
              <Input
                id="totp-code"
                v-model="totpCode"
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
                aria-describedby="totp-code-hint"
                class="h-10 font-mono tracking-[0.35em]"
                required
              />
            </Field>
            <div class="flex flex-wrap gap-3">
              <Button type="submit" size="lg" class="h-10 flex-1" :disabled="isSubmitting">
                {{ isSubmitting ? 'Verifying…' : 'Verify code' }}
              </Button>
              <Button type="button" variant="ghost" size="lg" class="h-10" @click="startOver">
                Start over
              </Button>
            </div>
          </form>
        </motion.div>
      </AnimatePresence>
    </div>

    <template #footer>
      <span class="text-muted-foreground">New server?</span>
      <RouterLink
        :to="{ name: 'setup' }"
        class="font-medium underline underline-offset-4 hover:text-primary"
      >
        Run first-time setup
      </RouterLink>
    </template>
  </AuthPanel>
</template>
