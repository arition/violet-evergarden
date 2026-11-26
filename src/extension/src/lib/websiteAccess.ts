import { browser } from 'wxt/browser'

/**
 * The optional browser grant that passive capture needs: access to every `http:` and `https:`
 * site. The owner gives it from a click in settings and can take it back there or in the
 * browser's own extension settings. It is separate from the owner's pause switch and from the
 * single server origin the Device Token is sent to, which stays fixed whatever this grants.
 */
export const websiteAccessOrigins = ['http://*/*', 'https://*/*']

/** Whether the browser currently grants access to websites. */
export async function hasWebsiteAccess(): Promise<boolean> {
  try {
    return await browser.permissions.contains({ origins: websiteAccessOrigins })
  } catch {
    return false
  }
}
