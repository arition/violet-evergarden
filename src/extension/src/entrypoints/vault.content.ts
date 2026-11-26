import { browser } from 'wxt/browser'
import { defineContentScript } from 'wxt/utils/define-content-script'
import { VaultCommands } from '@/content/vaultCommands'
import { isVaultContentCommand } from '@/lib/vaultCapture'

/**
 * Vault content script. Like the passive observer it has no `matches` and is not in the
 * manifest: the background injects it with `scripting.executeScript` only after the owner
 * clicked **Save to Vault** or **Save Image to Vault**, into the tab or frame of that click, and
 * then sends it commands. Injecting it again stops the older copy in the same document.
 */
export default defineContentScript({
  registration: 'runtime',
  main(ctx) {
    const commands = new VaultCommands(window, ctx.signal)
    const onMessage = (
      message: unknown,
      sender: { id?: string; tab?: unknown },
      sendResponse: (response: unknown) => void,
    ) => {
      // Only the background, which has no tab, may command the script.
      if (sender.id !== browser.runtime.id || sender.tab !== undefined) {
        return false
      }
      if (!isVaultContentCommand(message)) {
        return false
      }
      commands.handle(message).then(sendResponse, () => sendResponse(null))
      // Keeps the response channel open in both Chromium and Firefox.
      return true
    }
    browser.runtime.onMessage.addListener(onMessage)
    ctx.onInvalidated(() => browser.runtime.onMessage.removeListener(onMessage))
  },
})
