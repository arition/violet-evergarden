import { onScopeDispose } from 'vue'
import { askServerForOwnerSession } from '@/lib/ownerSession'

/** Same-origin stream of library change notices. The browser sends the session cookie with it. */
export const libraryEventsPath = '/api/events/stream'

/** Notices the backend sends when items or their enrichment change. Each carries only an ID. */
export const libraryEventNames = [
  'item-captured',
  'item-promoted',
  'local-enrichment-completed',
  'deep-enrichment-completed',
] as const

/** Errors in a row, while the browser retries on its own, before the session is checked. */
const maxConsecutiveErrors = 3
const firstRetryDelayMs = 2_000
const maxRetryDelayMs = 60_000

interface LibraryEventsOptions {
  /** Called for every change notice, and after a reconnect because missed notices are not replayed. */
  onChange: () => void
  /** Called when the stream fails because the owner's session has ended. */
  onSessionEnded: () => void
}

/**
 * Listens to the backend's live library events while the calling component is mounted.
 *
 * The browser reconnects by itself after a dropped connection. When the server refuses the
 * stream, or errors keep coming, this closes it, asks the server whether the session is still
 * active, and reconnects with a growing delay if it is or if the server cannot be reached.
 */
export function useLibraryEvents(options: LibraryEventsOptions) {
  let source: EventSource | null = null
  let retryTimer: ReturnType<typeof setTimeout> | undefined
  let consecutiveErrors = 0
  let reconnectAttempts = 0
  let hasConnected = false
  let isStopped = false

  function connect() {
    if (isStopped || typeof EventSource === 'undefined') return
    const stream = new EventSource(libraryEventsPath)
    source = stream
    for (const name of libraryEventNames) {
      stream.addEventListener(name, () => options.onChange())
    }
    stream.addEventListener('open', () => {
      consecutiveErrors = 0
      reconnectAttempts = 0
      if (hasConnected) options.onChange()
      hasConnected = true
    })
    stream.addEventListener('error', () => void handleError(stream))
  }

  async function handleError(stream: EventSource) {
    if (stream !== source) return
    consecutiveErrors += 1
    if (stream.readyState !== EventSource.CLOSED && consecutiveErrors < maxConsecutiveErrors) {
      return
    }
    stream.close()
    source = null
    const session = await askServerForOwnerSession()
    if (isStopped) return
    if (session === 'signed-out') {
      options.onSessionEnded()
      return
    }
    const delay = Math.min(firstRetryDelayMs * 2 ** reconnectAttempts, maxRetryDelayMs)
    reconnectAttempts += 1
    consecutiveErrors = 0
    retryTimer = setTimeout(connect, delay)
  }

  connect()
  onScopeDispose(() => {
    isStopped = true
    clearTimeout(retryTimer)
    source?.close()
    source = null
  })
}
