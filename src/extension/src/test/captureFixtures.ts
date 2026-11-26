import type { QueuedCapture } from '@/lib/captureContract'

/** A synthetic passive webpage capture. */
export function webpageCapture(index: number): QueuedCapture {
  return {
    kind: 'webpage',
    request: {
      tier: 'Stream',
      url: `https://example.com/articles/${index}`,
      title: `Synthetic article ${index}`,
      readableMarkdown: `# Synthetic article ${index}\n\nFixture text.`,
    },
  }
}

/** A synthetic explicit image capture with a tiny Base64 payload. */
export function imageCapture(index: number): QueuedCapture {
  return {
    kind: 'image',
    request: {
      tier: 'Vault',
      bytes: btoa(`synthetic image ${index}`),
      url: `https://images.example.com/${index}.png`,
      sourcePageUrl: `https://example.com/gallery/${index}`,
      title: `Synthetic image ${index}`,
    },
  }
}
