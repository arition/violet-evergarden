<script setup lang="ts">
import { Info } from '@lucide/vue'
import { useId } from 'vue'

/** Props for the Telegram bot usage reference shown under the bot settings. */
interface TelegramBotUsageGuideProps {
  /** Whether the server signs snapshot and image links, which the View Snapshot and View Image buttons need. */
  signedLinksEnabled: boolean
}

defineProps<TelegramBotUsageGuideProps>()

const headingId = useId()

/** Inline action buttons the bot attaches to item replies, in Telegram display order. */
const replyButtons = [
  { label: 'Open Original', detail: 'opens the saved page or image at its source.' },
  { label: 'View Snapshot', detail: 'opens the page as Violet captured it.' },
  { label: 'View Image', detail: 'opens the stored image.' },
  { label: 'Find Similar', detail: 'searches for images that look like this one.' },
  { label: 'Add Tag', detail: 'asks for a tag and adds it to the item.' },
  { label: 'Delete', detail: 'removes the item after you confirm.' },
]
</script>

<template>
  <div :aria-labelledby="headingId" role="group" class="flex flex-col gap-3 rounded-xl border p-4">
    <h3 :id="headingId" class="font-medium">Using the bot</h3>
    <dl class="flex flex-col gap-3 text-sm">
      <div class="flex flex-col gap-1">
        <dt class="font-medium">Save to Vault</dt>
        <dd class="text-pretty text-muted-foreground">
          Send a link, a photo, or an image sent as a file (uncompressed). Forwarded messages with
          links or images are saved too.
        </dd>
      </div>
      <div class="flex flex-col gap-1">
        <dt class="font-medium">Search</dt>
        <dd class="flex flex-col gap-1 text-pretty text-muted-foreground">
          <span><code>/search &lt;query&gt;</code> finds saved pages and images.</span>
          <span>
            <code>/similar</code> finds similar images. Send it as a photo caption, or reply
            <code>/similar</code> to an image.
          </span>
          <span><code>/help</code> shows this guide in Telegram.</span>
        </dd>
      </div>
      <div class="flex flex-col gap-1">
        <dt class="font-medium">Result buttons</dt>
        <dd>
          <ul class="flex flex-col gap-1 text-pretty text-muted-foreground">
            <li v-for="button in replyButtons" :key="button.label">
              <span class="font-medium text-foreground">{{ button.label }}</span>
              {{ button.detail }}
            </li>
          </ul>
        </dd>
      </div>
    </dl>
    <p v-if="!signedLinksEnabled" class="flex items-start gap-2 text-sm text-pretty">
      <Info aria-hidden="true" class="mt-0.5 size-4 shrink-0 text-muted-foreground" />
      <span>
        View Snapshot and View Image buttons stay hidden until the operator sets
        <code>SignedLinks__SigningKey</code> on the server.
      </span>
    </p>
  </div>
</template>
