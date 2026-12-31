import { onScopeDispose, shallowRef, watch } from 'vue'
import type { Ref } from 'vue'
import { compareLibraryOrder, fetchLibraryPage, refreshLibraryPages } from '@/lib/libraryApi'
import type { LibraryItem, LibraryPage } from '@/lib/libraryApi'
import type { LibraryFilters } from '@/lib/libraryView'
import { isAbortError } from '@/lib/ownerApi'
import type { OwnerApiResponse } from '@/lib/ownerApi'

/** Whether the first page for the current filter is loading, shown, or failed. */
export type LibraryFeedStatus = 'loading' | 'ready' | 'error'

/** What went wrong with the last request for the current filter. */
export type LibraryFeedError = 'unreachable' | 'unavailable' | 'session-ended'

/**
 * Loads items for a filter page by page and keeps them current.
 *
 * All requests for one filter run one after another, so a refresh and "load more" never race.
 * A new filter aborts the old requests, and any answer that arrives for an old filter is
 * dropped. At most one refresh waits behind the request in flight, however many live updates
 * arrive.
 */
export function useLibraryFeed(filters: Ref<LibraryFilters>, onUnauthorized: () => void) {
  const items = shallowRef<LibraryItem[]>([])
  const nextCursor = shallowRef<string | null>(null)
  const status = shallowRef<LibraryFeedStatus>('loading')
  const error = shallowRef<LibraryFeedError | null>(null)
  const isLoadingMore = shallowRef(false)
  /** IDs a refresh added since the last filter change, so the view can animate only those. */
  const arrivedIds = shallowRef<ReadonlySet<string>>(new Set())

  let controller = new AbortController()
  let queue: Promise<void> = Promise.resolve()
  let isRefreshWaiting = false

  /** Queues `task` behind the current filter's requests. It is skipped if the filter changes first. */
  function enqueue(task: (signal: AbortSignal) => Promise<void>): Promise<void> {
    const signal = controller.signal
    queue = queue
      .then(() => (signal.aborted ? undefined : task(signal)))
      .catch((caught: unknown) => {
        if (signal.aborted || isAbortError(caught)) return
        error.value = 'unreachable'
        if (items.value.length === 0) status.value = 'error'
      })
    return queue
  }

  /** Requests a page and returns it, or records why it could not be shown. */
  async function requestPage(cursor: string | null, signal: AbortSignal) {
    if (signal.aborted) return null
    const response: OwnerApiResponse<LibraryPage> = await fetchLibraryPage(
      filters.value,
      cursor,
      signal,
    )
    if (signal.aborted) return null
    if (
      response.status === 200 &&
      response.body !== null &&
      Array.isArray(response.body.items) &&
      (response.body.nextCursor === null || response.body.nextCursor !== cursor)
    ) {
      error.value = null
      return response.body
    }
    if (response.status === 401) {
      error.value = 'session-ended'
      onUnauthorized()
    } else {
      error.value = 'unavailable'
    }
    return null
  }

  /** Starts over for the current filter. Also used to retry after a failed first page. */
  function reload() {
    controller.abort()
    controller = new AbortController()
    queue = Promise.resolve()
    isRefreshWaiting = false
    items.value = []
    nextCursor.value = null
    arrivedIds.value = new Set()
    status.value = 'loading'
    error.value = null
    isLoadingMore.value = false
    return enqueue(async (signal) => {
      const page = await requestPage(null, signal)
      if (signal.aborted) return
      if (page === null) {
        status.value = 'error'
        return
      }
      items.value = page.items
      nextCursor.value = page.nextCursor
      status.value = 'ready'
    })
  }

  /** Appends the next page, if there is one and none is loading. */
  function loadMore() {
    if (status.value !== 'ready' || nextCursor.value === null || isLoadingMore.value) {
      return Promise.resolve()
    }
    isLoadingMore.value = true
    return enqueue(async (signal) => {
      try {
        // A refresh ahead of this request may already have reached the end.
        if (nextCursor.value === null) return
        const page = await requestPage(nextCursor.value, signal)
        if (page === null || signal.aborted) return
        const shownIds = new Set(items.value.map((item) => item.id))
        items.value = [...items.value, ...page.items.filter((item) => !shownIds.has(item.id))]
        nextCursor.value = page.nextCursor
      } finally {
        if (!signal.aborted) isLoadingMore.value = false
      }
    })
  }

  /** Rechecks the loaded range after a live update or reconnect. */
  function refresh() {
    if (status.value === 'error') {
      return reload()
    }
    if (isRefreshWaiting) {
      return Promise.resolve()
    }
    // An update during the first load still refreshes afterwards, in case the first answer predates it.
    isRefreshWaiting = true
    return enqueue(async (signal) => {
      isRefreshWaiting = false
      if (status.value !== 'ready') return
      const refreshed = await refreshLibraryPages(
        { items: items.value, nextCursor: nextCursor.value },
        (cursor) => requestPage(cursor, signal),
      )
      if (refreshed === null || signal.aborted) return
      const shownIds = new Set(items.value.map((item) => item.id))
      // If the last item left the filter, its replacements from the next page aren't arrivals.
      const boundary = nextCursor.value === null ? undefined : items.value.at(-1)
      const added = refreshed.items
        .filter(
          (item) =>
            !shownIds.has(item.id) && (!boundary || compareLibraryOrder(item, boundary) < 0),
        )
        .map((item) => item.id)
      if (added.length > 0) {
        arrivedIds.value = new Set([...arrivedIds.value, ...added])
      }
      items.value = refreshed.items
      nextCursor.value = refreshed.nextCursor
    })
  }

  /** Moves a loaded Stream item to Vault on screen, or drops it when the filter shows only Stream. */
  function applyPromotion(itemId: string) {
    const match = items.value.find((item) => item.id === itemId)
    if (match === undefined) return
    if (filters.value.tier !== 'Stream') {
      if (match.tier === 'Vault' && match.expiresAt === null) return
      items.value = items.value.map((item) =>
        item.id === itemId ? { ...item, tier: 'Vault', expiresAt: null } : item,
      )
      return
    }
    items.value = items.value.filter((item) => item.id !== itemId)
    // Older items remain on the server, so start over instead of showing an empty library.
    if (items.value.length === 0 && nextCursor.value !== null) void reload()
  }

  /**
   * Shows a promotion the server has confirmed without waiting for a refresh. It is applied again
   * behind any request in flight, whose answer may predate the promotion.
   */
  function markPromoted(itemId: string) {
    applyPromotion(itemId)
    void enqueue(async () => applyPromotion(itemId))
  }

  watch(
    () => {
      const { tier, media, collectionId, tagId } = filters.value
      return `${tier}|${media}|${collectionId ?? ''}|${tagId ?? ''}`
    },
    () => void reload(),
    { immediate: true },
  )
  onScopeDispose(() => controller.abort())

  return {
    items,
    nextCursor,
    status,
    error,
    isLoadingMore,
    arrivedIds,
    reload,
    loadMore,
    refresh,
    markPromoted,
  }
}
