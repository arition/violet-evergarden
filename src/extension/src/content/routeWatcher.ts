/** How often the URL is compared, for History API changes that fire no event in this world. */
export const routePollIntervalMs = 1_000

/**
 * Calls `onChange` with the new URL whenever a single-page app changes the address without
 * loading a new document.
 *
 * `pushState` and `replaceState` fire no event, and a content script runs in its own world so
 * it cannot wrap the page's `history` methods. This listens for `popstate`, `hashchange` and,
 * where supported, the Navigation API's `currententrychange` (fired after the URL commits),
 * and compares the URL once a second to catch the rest. Everything stops when `signal` aborts.
 */
export function watchRouteChanges(
  win: Window,
  onChange: (url: string) => void,
  signal: AbortSignal,
) {
  let lastUrl = win.location.href
  const compare = () => {
    const url = win.location.href
    if (url !== lastUrl) {
      lastUrl = url
      onChange(url)
    }
  }
  win.addEventListener('popstate', compare, { signal })
  win.addEventListener('hashchange', compare, { signal })
  const navigation = (win as Window & { navigation?: EventTarget }).navigation
  navigation?.addEventListener('currententrychange', compare, { signal })
  const interval = win.setInterval(compare, routePollIntervalMs)
  signal.addEventListener('abort', () => win.clearInterval(interval), { once: true })
}
