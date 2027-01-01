import { onBeforeUnmount, onMounted, shallowRef } from 'vue'
import { browser } from 'wxt/browser'
import { requestBackground } from '@/lib/backgroundMessages'
import type { BackgroundRequest } from '@/lib/backgroundMessages'
import type { CurrentTabStatus, ExtensionStatus } from '@/lib/extensionStatus'
import { describeProblem } from '@/lib/statusText'

/** Message shown when the background does not answer a page's request. */
export const backgroundUnavailableMessage =
  'The extension’s background isn’t responding. Reload the extension and try again.'

/** Runs one request from a page. Resolves true when the background did what was asked. */
export type BackgroundAction = (request: BackgroundRequest) => Promise<boolean>

/** Options for `useExtensionStatus`. */
export interface ExtensionStatusOptions {
  /** How often the page rereads status while visible. Defaults to 5 seconds. */
  refreshIntervalMs?: number
  /**
   * Whether to track passive capture status for the tab that was active when the page mounted.
   * When the popup opens from the toolbar button, `activeTab` grants access to that tab.
   */
  trackActiveTab?: boolean
}

/**
 * Keeps an extension page's view of the background status fresh.
 *
 * While the page is visible it refreshes every few seconds. If a pairing is waiting for
 * approval, each refresh also asks the background to check the server, which keeps a
 * suspended MV3 service worker polling at the pace the backend allows. With `trackActiveTab`,
 * refreshes also read the active tab's passive capture status, and successful actions reread it
 * so pause or rule changes appear on the page card right away.
 */
export function useExtensionStatus(options: ExtensionStatusOptions = {}) {
  const { refreshIntervalMs = 5_000, trackActiveTab = false } = options
  const status = shallowRef<ExtensionStatus | null>(null)
  /** Passive capture status of the tracked tab, or null before it loads or when unreadable. */
  const tabStatus = shallowRef<CurrentTabStatus | null>(null)
  const message = shallowRef('')
  const isBusy = shallowRef(false)
  let latestRequestId = 0
  let refreshTimer: ReturnType<typeof setInterval> | undefined
  let trackedTabId: number | null = null
  let isUnmounted = false

  /** Sends a request and applies only the newest reply so a slow refresh cannot overwrite an action. */
  async function send(request: BackgroundRequest) {
    const requestId = ++latestRequestId
    try {
      const reply = await requestBackground(request)
      if (!isUnmounted && requestId === latestRequestId) {
        status.value = reply.status
        if (reply.tabStatus !== undefined) {
          tabStatus.value = reply.tabStatus
        }
      }
      return reply
    } catch {
      return null
    }
  }

  /** Runs an owner action, refreshes the tracked tab on success, and records any problem message. */
  const act: BackgroundAction = async (request) => {
    isBusy.value = true
    message.value = ''
    try {
      const effectiveRequest: BackgroundRequest =
        request.type === 'status' && trackedTabId !== null
          ? { type: 'tab/status', tabId: trackedTabId }
          : request
      const reply = await send(effectiveRequest)
      if (reply === null) {
        if (!isUnmounted) {
          message.value = backgroundUnavailableMessage
        }
        return false
      }
      if (reply.problem !== null) {
        if (!isUnmounted) {
          message.value = describeProblem(reply.problem, reply.retryAfterSeconds)
        }
        return false
      }
      // Action replies carry fresh global status without `tabStatus`, so reread the tracked tab.
      if (trackedTabId !== null && effectiveRequest.type !== 'tab/status') {
        await send({ type: 'tab/status', tabId: trackedTabId })
      }
      return true
    } finally {
      isBusy.value = false
    }
  }

  /** Rereads status, or checks a pending pairing, unless the page is hidden, busy, or unmounted. */
  async function refresh() {
    if (isUnmounted || document.visibilityState === 'hidden' || isBusy.value) {
      return
    }
    const statusRequest: BackgroundRequest =
      trackedTabId !== null ? { type: 'tab/status', tabId: trackedTabId } : { type: 'status' }
    const request: BackgroundRequest = status.value?.pairing
      ? { type: 'pairing/poll' }
      : statusRequest
    const reply = await send(request)
    if (isUnmounted) {
      return
    }
    if (request.type === 'pairing/poll' && reply?.status.connection && trackedTabId !== null) {
      await send({ type: 'tab/status', tabId: trackedTabId })
    }
    if (reply?.problem === 'expired' || reply?.problem === 'redirected') {
      message.value = describeProblem(reply.problem, null)
    } else if (reply === null && status.value === null) {
      message.value = backgroundUnavailableMessage
    }
  }

  onMounted(async () => {
    refreshTimer = setInterval(() => void refresh(), refreshIntervalMs)
    if (trackActiveTab) {
      trackedTabId = await readActiveTabId()
    }
    await refresh()
  })
  onBeforeUnmount(() => {
    isUnmounted = true
    clearInterval(refreshTimer)
  })

  return { status, tabStatus, message, isBusy, act, refresh }
}

/** Reads the ID of the active tab in the current window, or null when none is available. */
async function readActiveTabId(): Promise<number | null> {
  try {
    const [tab] = await browser.tabs.query({ active: true, currentWindow: true })
    return tab?.id ?? null
  } catch {
    return null
  }
}
