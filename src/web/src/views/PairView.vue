<script setup lang="ts">
import { CircleCheck } from '@lucide/vue'
import { AnimatePresence, motion } from 'motion-v'
import { onBeforeUnmount, shallowRef } from 'vue'
import { RouterLink, useRouter } from 'vue-router'
import AuthPanel from '@/components/AuthPanel.vue'
import { Alert, AlertDescription } from '@/components/ui/alert'
import { Button } from '@/components/ui/button'
import { Field, FieldDescription, FieldLabel } from '@/components/ui/field'
import { Input } from '@/components/ui/input'
import { callAuthApi, describeAuthFailure, unreachableMessage } from '@/lib/authApi'
import { vFocusOnMount } from '@/lib/focus'
import { stepMotion, stepTransition } from '@/lib/motion'
import { recheckOwnerSession } from '@/lib/ownerSession'
import {
  approvalCodeInputPattern,
  isApprovalCode,
  pairingPath,
  rememberApprovalCode,
  takeRememberedApprovalCode,
} from '@/lib/pairingLink'

const router = useRouter()

const remembered = takeRememberedApprovalCode()
const approvalCode = shallowRef(remembered.code ?? '')
const isApproved = shallowRef(false)
const errorMessage = shallowRef(
  remembered.linkWasRejected
    ? 'The pairing link didn’t contain a valid code. Paste the code shown by the extension.'
    : '',
)
const isSubmitting = shallowRef(false)

/** Approves the extension's pending request so it can collect its device token. */
async function approveExtension() {
  const code = approvalCode.value.trim()
  if (isSubmitting.value) {
    return
  }
  if (!isApprovalCode(code)) {
    errorMessage.value = 'Paste the full 43-character code shown by the extension.'
    return
  }
  errorMessage.value = ''
  isSubmitting.value = true
  try {
    const response = await callAuthApi('/api/auth/devices/pair-approve', {
      json: { approvalCode: code },
    })
    if (response.status === 204) {
      approvalCode.value = ''
      isApproved.value = true
    } else if (response.status === 404) {
      errorMessage.value =
        'This code has expired, was already approved, or doesn’t exist. Start pairing again in the extension.'
    } else if (response.status === 401 && !(await recheckOwnerSession())) {
      // Keep the code in memory only, so it is ready after the owner signs in again.
      rememberApprovalCode(code)
      await router.replace({ name: 'login', query: { next: pairingPath } })
    } else {
      errorMessage.value = describeAuthFailure(response)
    }
  } catch {
    errorMessage.value = unreachableMessage
  } finally {
    isSubmitting.value = false
  }
}

// Do not keep a typed code around after leaving the screen.
onBeforeUnmount(() => {
  approvalCode.value = ''
})
</script>

<template>
  <AuthPanel
    title="Approve browser extension"
    description="Let a browser extension save captures to Violet with its own revocable token."
  >
    <AnimatePresence mode="wait" :initial="false">
      <motion.div
        v-if="!isApproved"
        key="approve"
        v-bind="stepMotion"
        :transition="stepTransition"
        class="flex flex-col gap-6"
      >
        <Alert v-if="errorMessage" variant="destructive">
          <AlertDescription>{{ errorMessage }}</AlertDescription>
        </Alert>
        <form method="post" class="flex flex-col gap-6" @submit.prevent="approveExtension">
          <Field>
            <FieldLabel for="approval-code">Pairing code</FieldLabel>
            <FieldDescription id="approval-code-hint">
              Approve only a request you just started from your own extension. Codes expire after 5
              minutes.
            </FieldDescription>
            <Input
              id="approval-code"
              v-model="approvalCode"
              name="approval-code"
              type="text"
              autocomplete="off"
              autocapitalize="none"
              autocorrect="off"
              spellcheck="false"
              :pattern="`\\s*${approvalCodeInputPattern}\\s*`"
              enterkeyhint="done"
              aria-describedby="approval-code-hint"
              class="h-10 font-mono text-sm"
              required
            />
          </Field>
          <Button type="submit" size="lg" class="h-10" :disabled="isSubmitting">
            {{ isSubmitting ? 'Approving…' : 'Approve extension' }}
          </Button>
        </form>
      </motion.div>

      <motion.div
        v-else
        key="approved"
        v-bind="stepMotion"
        :transition="stepTransition"
        class="flex flex-col gap-4"
      >
        <div role="status" class="flex items-start gap-3">
          <CircleCheck aria-hidden="true" class="mt-0.5 size-5 shrink-0 text-emerald-600" />
          <p
            v-focus-on-mount
            tabindex="-1"
            class="font-medium outline-none focus-visible:rounded-sm focus-visible:ring-2 focus-visible:ring-ring"
          >
            Extension approved. Return to the extension to finish pairing.
          </p>
        </div>
        <p class="text-sm text-muted-foreground">
          The extension has 5 minutes to collect its token. Each extension gets its own token, so
          revoking one later leaves your other devices signed in.
        </p>
      </motion.div>
    </AnimatePresence>

    <template #footer>
      <RouterLink
        :to="{ name: 'home' }"
        class="font-medium underline underline-offset-4 hover:text-primary"
      >
        Back to Violet
      </RouterLink>
    </template>
  </AuthPanel>
</template>
