import { browser } from 'wxt/browser'
import { defineBackground } from 'wxt/utils/define-background'
import { BackgroundService, isExtensionPageSender } from '@/background/backgroundService'
import { CaptureOutbox } from '@/background/captureOutbox'
import { restrictLocalStorageToExtensionContexts } from '@/background/deviceConnection'
import { ExtensionMetricsStore } from '@/background/extensionMetrics'
import { createSaveImageMenu, showImageSaveResult } from '@/background/vaultCapture'
import { isBackgroundRequest } from '@/lib/backgroundMessages'
import { isPassiveContentRequest } from '@/lib/passiveObservation'
import type { PassiveSessionReply } from '@/lib/passiveObservation'
import { isVaultPageSaveRequest, saveImageMenuId } from '@/lib/vaultCapture'
import type { VaultSaveReply } from '@/lib/vaultCapture'

/**
 * Background context: the only place that reads the Device Token, talks to the server and
 * drains the outbox. Listeners are registered synchronously so a suspended MV3 service worker
 * receives the event that woke it.
 */
export default defineBackground(() => {
  const service = Promise.all([
    restrictLocalStorageToExtensionContexts(),
    CaptureOutbox.open(),
    ExtensionMetricsStore.open(),
  ]).then(([, outbox, metrics]) => new BackgroundService({ outbox, metrics }))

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

  // The popup's Save to Vault, for the tab it shows. Only the extension's own pages may ask.
  browser.runtime.onMessage.addListener((message, sender, sendResponse) => {
    if (!isVaultPageSaveRequest(message) || !isExtensionPageSender(sender)) {
      return false
    }
    const refused: VaultSaveReply = { ok: false, problem: 'page-unavailable' }
    service
      .then((background) => background.vault.savePage(message))
      .then(sendResponse, () => sendResponse(refused))
    return true
  })

  // Save Image to Vault, from the browser's own context menu click on an image.
  browser.contextMenus.onClicked.addListener((info, tab) => {
    if (info.menuItemId !== saveImageMenuId) {
      return
    }
    void service
      .then((background) => background.vault.saveImage(info, tab))
      .then((reply) => showImageSaveResult(tab?.id, reply))
  })
  void createSaveImageMenu()

  // Passive observers in web pages. The sender is checked against the tab and session there.
  browser.runtime.onMessage.addListener((message, sender, sendResponse) => {
    if (!isPassiveContentRequest(message)) {
      return false
    }
    const refused: PassiveSessionReply = { capture: 'none', queued: false }
    service
      .then((background) => background.passiveTabs.handleRequest(message, sender))
      .then(sendResponse, () => sendResponse(refused))
    return true
  })

  // A tab that becomes active, finishes loading or changes URL is checked again.
  browser.tabs.onActivated.addListener(({ tabId }) => {
    void service.then((background) => background.passiveTabs.observeTab(tabId))
  })
  browser.tabs.onUpdated.addListener((tabId, change, tab) => {
    if (tab.active && (change.status === 'complete' || change.url !== undefined)) {
      void service.then((background) => background.passiveTabs.observeTab(tabId))
    }
  })
  browser.tabs.onRemoved.addListener((tabId) => {
    void service.then((background) => background.passiveTabs.forgetTab(tabId))
  })
  browser.windows.onFocusChanged.addListener((windowId) => {
    if (windowId !== browser.windows.WINDOW_ID_NONE) {
      void service.then((background) => background.passiveTabs.observeFocusedTab())
    }
  })
  // Taking website access back stops every observer straight away.
  browser.permissions.onRemoved.addListener(() => {
    void service.then((background) => background.passiveTabs.refreshAll())
  })

  browser.alarms.onAlarm.addListener((alarm) => {
    void service.then((background) => background.handleAlarm(alarm.name))
  })

  // Granting the server origin again lets delivery continue straight away, and granting
  // website access starts observing the active tab.
  browser.permissions.onAdded.addListener(() => {
    void service.then((background) =>
      Promise.all([background.deliverNow(), background.passiveTabs.refreshAll()]),
    )
  })

  // The worker starts fresh after a browser restart or suspension; resume any queued delivery
  // and pick up the active tab.
  void service.then((background) =>
    Promise.all([background.resume(), background.passiveTabs.refreshAll()]),
  )
})
