import { browser } from 'wxt/browser'
import { defineContentScript } from 'wxt/utils/define-content-script'
import { PassiveObserver } from '@/content/passiveObserver'
import { isPassiveBackgroundCommand } from '@/lib/passiveObservation'
import type { PassiveSessionReply } from '@/lib/passiveObservation'

/**
 * Passive observer content script. It has no `matches` and is not listed in the manifest: the
 * background injects it with `scripting.executeScript` into a tab's top frame, and only after
 * the privacy policy allowed that tab. When the extension injects it again, WXT stops the older
 * copy in the same page.
 */
export default defineContentScript({
  registration: 'runtime',
  main(ctx) {
    const observer = new PassiveObserver({
      window,
      signal: ctx.signal,
      send: (request) => browser.runtime.sendMessage(request) as Promise<PassiveSessionReply>,
    })
    const onMessage = (
      message: unknown,
      sender: { id?: string; tab?: unknown },
      sendResponse: (response: boolean) => void,
    ) => {
      // Only the background, which has no tab, may command the observer.
      if (sender.id !== browser.runtime.id || sender.tab !== undefined) {
        return false
      }
      if (isPassiveBackgroundCommand(message)) {
        sendResponse(observer.handleCommand(message))
      }
      return false
    }
    browser.runtime.onMessage.addListener(onMessage)
    ctx.onInvalidated(() => browser.runtime.onMessage.removeListener(onMessage))
    void observer.start()
  },
})
