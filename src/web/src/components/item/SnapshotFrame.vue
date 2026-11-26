<script setup lang="ts">
import { CircleAlert } from '@lucide/vue'
import { onMounted, onScopeDispose, shallowRef } from 'vue'
import { Alert, AlertDescription, AlertTitle } from '@/components/ui/alert'
import { Button } from '@/components/ui/button'
import { Skeleton } from '@/components/ui/skeleton'
import { describeAuthFailure, unreachableMessage } from '@/lib/authApi'
import { confirmOwnerSessionOrEnd } from '@/lib/ownerSession'
import { issueSnapshotLink } from '@/lib/snapshotLink'

/** Props accepted by the `SnapshotFrame` panel. */
interface SnapshotFrameProps {
  /** The Vault webpage whose archived HTML to show. */
  itemId: string
  /** The item's visible title, used to name the frame. */
  title: string
}

const props = defineProps<SnapshotFrameProps>()

const emit = defineEmits<{
  /** The browser session ended; the parent should send the owner to sign in. */
  sessionEnded: []
}>()

const frameSrc = shallowRef<string | null>(null)
const status = shallowRef<'loading' | 'ready' | 'error'>('loading')
const failureMessage = shallowRef('')
let isMounted = true

/**
 * Gets a fresh signed link each time the tab opens. The link lasts five minutes, which is only
 * long enough to load the frame, so it is never cached for later.
 */
async function load() {
  status.value = 'loading'
  frameSrc.value = null
  try {
    const result = await issueSnapshotLink(props.itemId)
    if (!isMounted) return
    if (result.link !== null) {
      frameSrc.value = result.link.src
      status.value = 'ready'
      return
    }
    const { response } = result
    if (response.status === 401) {
      if (!(await confirmOwnerSessionOrEnd(() => emit('sessionEnded')))) return
      failureMessage.value = 'Violet couldn’t open the snapshot. Try again.'
    } else if (response.status === 404) {
      failureMessage.value = 'This page has no stored snapshot.'
    } else if (response.status === 503) {
      failureMessage.value =
        'Snapshot viewing isn’t set up on this server. Ask whoever runs Violet to configure signed links.'
    } else if (response.status === 200) {
      // The server answered with a link this page won't frame. It is neither shown nor logged.
      failureMessage.value = 'Violet couldn’t open the snapshot. Try again.'
    } else {
      failureMessage.value = describeAuthFailure(response)
    }
  } catch {
    if (!isMounted) return
    failureMessage.value = unreachableMessage
  }
  if (isMounted) status.value = 'error'
}

onMounted(() => void load())
onScopeDispose(() => {
  isMounted = false
})
</script>

<template>
  <div class="flex flex-col gap-3">
    <div v-if="status === 'loading'" class="flex flex-col gap-2">
      <p role="status" class="sr-only">Opening the snapshot…</p>
      <Skeleton class="h-[75dvh] w-full rounded-lg motion-reduce:animate-none" aria-hidden="true" />
    </div>
    <Alert v-else-if="status === 'error'" variant="destructive">
      <CircleAlert aria-hidden="true" />
      <AlertTitle>Snapshot didn’t open</AlertTitle>
      <AlertDescription class="flex flex-col items-start gap-2">
        <p>{{ failureMessage }}</p>
        <Button type="button" variant="outline" size="sm" @click="load">Try Again</Button>
      </AlertDescription>
    </Alert>
    <template v-else-if="frameSrc">
      <p class="text-sm text-muted-foreground">
        The page as it was saved. Its scripts are off and it can’t reach your session.
      </p>
      <!-- An empty sandbox gives the archive an opaque origin with no scripts, forms, popups or top navigation. It is set before src, and the element is attached only after both. -->
      <iframe
        sandbox=""
        referrerpolicy="no-referrer"
        :src="frameSrc"
        :title="`Archived snapshot of ${title}`"
        class="h-[75dvh] w-full rounded-lg border bg-white"
      />
    </template>
  </div>
</template>
