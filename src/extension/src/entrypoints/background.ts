import { browser } from 'wxt/browser'
import { defineBackground } from 'wxt/utils/define-background'
import { BackgroundService, isExtensionPageSender } from '@/background/backgroundService'
import { CaptureOutbox } from '@/background/captureOutbox'
import { restrictLocalStorageToExtensionContexts } from '@/background/deviceConnection'
import { isBackgroundRequest } from '@/lib/backgroundMessages'

/**
 * Background context: the only place that reads the Device Token, talks to the server and
 * drains the outbox. Listeners are registered synchronously so a suspended MV3 service worker
 * receives the event that woke it.
 */
export default defineBackground(() => {
  const service = Promise.all([
    restrictLocalStorageToExtensionContexts(),
    CaptureOutbox.open(),
  ]).then(([, outbox]) => new BackgroundService({ outbox }))

  browser.runtime.onMessage.addListener((message, sender, sendResponse) => {
    if (!isBackgroundRequest(message) || !isExtensionPageSender(sender)) {
      return false
    }
    service
      .then((background) => background.handleRequest(message))
      .then(sendResponse, () => sendResponse(null))
    // Keeps the response channel open in both Chromium and Firefox.
    return true
  })

  browser.alarms.onAlarm.addListener((alarm) => {
    void service.then((background) => background.handleAlarm(alarm.name))
  })

  // Granting the server origin again in settings lets delivery continue straight away.
  browser.permissions.onAdded.addListener(() => {
    void service.then((background) => background.deliverNow())
  })

  // The worker starts fresh after a browser restart or suspension; resume any queued delivery.
  void service.then((background) => background.resume())
})
