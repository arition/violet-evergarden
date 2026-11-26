<script setup lang="ts">
import { Check, Copy } from '@lucide/vue'
import { useTimeoutFn } from '@vueuse/core'
import { shallowRef } from 'vue'
import { Button } from '@/components/ui/button'

/** Props for a read-only value the owner can copy, such as a TOTP setup key. */
interface CopyableValueProps {
  label: string
  value: string
}

const props = defineProps<CopyableValueProps>()

/** Tracks the previous live-region message so VoiceOver announces repeated copy attempts. */
let lastAnnouncement = ''

const copyStatus = shallowRef<'idle' | 'copied' | 'failed'>('idle')
const statusAnnouncement = shallowRef('')

const { start: scheduleStatusReset, stop: cancelStatusReset } = useTimeoutFn(
  () => {
    copyStatus.value = 'idle'
    statusAnnouncement.value = ''
  },
  2000,
  { immediate: false },
)

/** Copies the value and announces the result next to the button for two seconds. */
async function copyValue() {
  cancelStatusReset()
  let message: string
  try {
    await navigator.clipboard.writeText(props.value)
    copyStatus.value = 'copied'
    message = 'Copied'
  } catch {
    copyStatus.value = 'failed'
    message = 'Copy failed'
  }
  if (message === lastAnnouncement) {
    message += '\u00A0'
  }
  lastAnnouncement = message
  statusAnnouncement.value = message
  scheduleStatusReset()
}
</script>

<template>
  <div class="flex flex-col gap-1.5">
    <span class="text-sm font-medium">{{ label }}</span>
    <div class="flex items-start gap-2">
      <code
        translate="no"
        class="min-w-0 flex-1 rounded-md bg-muted px-2.5 py-2 font-mono text-sm break-all select-all"
      >
        {{ value }}
      </code>
      <Button
        type="button"
        variant="outline"
        size="icon-lg"
        :aria-label="`Copy ${label}`"
        @click="copyValue"
      >
        <Check v-if="copyStatus === 'copied'" aria-hidden="true" />
        <Copy v-else aria-hidden="true" />
      </Button>
    </div>
    <span role="status" class="min-h-5 text-sm text-muted-foreground">
      {{ statusAnnouncement }}
    </span>
  </div>
</template>
