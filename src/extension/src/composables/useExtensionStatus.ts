import { onBeforeUnmount, onMounted, shallowRef } from 'vue'
import { requestBackground } from '@/lib/backgroundMessages'
import type { BackgroundRequest } from '@/lib/backgroundMessages'
import type { ExtensionStatus } from '@/lib/extensionStatus'
import { describeProblem } from '@/lib/statusText'

/** Message shown when the background does not answer a page's request. */
export const backgroundUnavailableMessage =
  'The extension’s background isn’t responding. Reload the extension and try again.'

/** Runs one request from a page. Resolves true when the background did what was asked. */
export type BackgroundAction = (request: BackgroundRequest) => Promise<boolean>

/**
 * Keeps an extension page's view of the background status fresh.
 *
 * While the page is visible it refreshes every few seconds. If a pairing is waiting for
 * approval, each refresh also asks the background to check the server, which keeps a
 * suspended MV3 service worker polling at the pace the backend allows.
 */
export function useExtensionStatus(refreshIntervalMs = 5_000) {
  const status = shallowRef<ExtensionStatus | null>(null)
  const message = shallowRef('')
  const isBusy = shallowRef(false)
  let latestRequest = 0
  let timer: ReturnType<typeof setInterval> | undefined

  /** Sends a request and keeps only the newest reply, so a slow refresh can't undo an action. */
  async function send(request: BackgroundRequest) {
    const requestNumber = ++latestRequest
    try {
      const reply = await requestBackground(request)
      if (requestNumber === latestRequest) {
        status.value = reply.status
      }
      return reply
    } catch {
      return null
    }
  }

  /** Runs an owner action and shows its problem, if any, in the page's status message. */
  const act: BackgroundAction = async (request) => {
    isBusy.value = true
    message.value = ''
    try {
      const reply = await send(request)
      if (reply === null) {
        message.value = backgroundUnavailableMessage
        return false
      }
      if (reply.problem !== null) {
        message.value = describeProblem(reply.problem, reply.retryAfterSeconds)
        return false
      }
      return true
    } finally {
      isBusy.value = false
    }
  }

  /** Rereads status, or checks a pending pairing, unless the page is hidden or busy. */
  async function refresh() {
    if (document.visibilityState === 'hidden' || isBusy.value) {
      return
    }
    const reply = await send(status.value?.pairing ? { type: 'pairing/poll' } : { type: 'status' })
    if (reply?.problem === 'expired' || reply?.problem === 'redirected') {
      message.value = describeProblem(reply.problem, null)
    } else if (reply === null && status.value === null) {
      message.value = backgroundUnavailableMessage
    }
  }

  onMounted(() => {
    void refresh()
    timer = setInterval(() => void refresh(), refreshIntervalMs)
  })
  onBeforeUnmount(() => clearInterval(timer))

  return { status, message, isBusy, act, refresh }
}
