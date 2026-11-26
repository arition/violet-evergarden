import { onScopeDispose, shallowRef, watch } from 'vue'
import type { Ref } from 'vue'
import { describeAuthFailure, unreachableMessage } from '@/lib/authApi'
import type { LibraryItemSummary } from '@/lib/libraryApi'
import type { LibraryFilters } from '@/lib/libraryView'
import { isAbortError } from '@/lib/ownerApi'
import type { OwnerApiResponse } from '@/lib/ownerApi'
import { findSimilarItems, searchByImage, searchByText } from '@/lib/searchApi'
import type { SearchHit } from '@/lib/searchApi'

/** Longest wait for one search, upload included. The server gives up after five seconds. */
export const searchTimeoutMs = 20_000

/** What the owner searched for: words, an image held in memory, or an image already in the library. */
export type WorkspaceSearchQuery =
  | { kind: 'text'; text: string }
  | { kind: 'image'; image: Blob }
  | { kind: 'similar'; item: LibraryItemSummary; assetId: string }

/** Whether results for the current query are loading, shown, or failed. */
export type WorkspaceSearchStatus = 'loading' | 'ready' | 'error'

/**
 * The last search in this tab, so returning from an item page shows it again. It lives only in
 * memory: never in storage or the address bar, and it is gone after a reload or sign-out.
 */
let rememberedQuery: WorkspaceSearchQuery | null = null

/** Drops the remembered search, for example when the owner signs out. */
export function forgetWorkspaceSearch() {
  rememberedQuery = null
}

/**
 * Runs text, uploaded image and "Find Similar" searches for the workspace.
 *
 * Only the newest query counts: starting another search or clearing aborts the request in flight,
 * and an answer for an older query is dropped. Each request is cut off after `searchTimeoutMs`.
 * Image searches use the tier and media filters and run again when those change.
 */
export function useWorkspaceSearch(filters: Ref<LibraryFilters>, onUnauthorized: () => void) {
  const query = shallowRef<WorkspaceSearchQuery | null>(rememberedQuery)
  const hits = shallowRef<SearchHit[]>([])
  const status = shallowRef<WorkspaceSearchStatus>('loading')
  const failure = shallowRef<string | null>(null)

  let generation = 0
  let controller: AbortController | null = null

  /** Starts a search for `next`, replacing any search still in flight. */
  async function run(next: WorkspaceSearchQuery) {
    generation += 1
    const runGeneration = generation
    controller?.abort()
    controller = new AbortController()
    const signal = AbortSignal.any([controller.signal, AbortSignal.timeout(searchTimeoutMs)])
    query.value = next
    rememberedQuery = next
    status.value = 'loading'
    failure.value = null
    hits.value = []
    try {
      const response = await request(next, signal)
      if (runGeneration !== generation) return
      if (response.status === 200 && Array.isArray(response.body)) {
        hits.value = response.body
        status.value = 'ready'
        return
      }
      if (response.status === 401) onUnauthorized()
      failure.value = describeSearchFailure(next, response)
    } catch (caught) {
      if (runGeneration !== generation) return
      if (isTimeoutError(caught)) {
        failure.value = 'Search took too long. Try again.'
      } else if (isAbortError(caught)) {
        return
      } else {
        failure.value = unreachableMessage
      }
    }
    status.value = 'error'
  }

  /** Sends the request that matches the kind of query. */
  function request(next: WorkspaceSearchQuery, signal: AbortSignal) {
    switch (next.kind) {
      case 'text':
        return searchByText(next.text, signal)
      case 'image':
        return searchByImage(next.image, filters.value, signal)
      case 'similar':
        return findSimilarItems(next.item.id, next.assetId, filters.value, signal)
    }
  }

  /** Leaves search and goes back to browsing. */
  function clear() {
    generation += 1
    controller?.abort()
    controller = null
    query.value = null
    rememberedQuery = null
    hits.value = []
    failure.value = null
  }

  /** Repeats the current search, for example after a failure. */
  function retry() {
    if (query.value !== null) void run(query.value)
  }

  watch(
    () => `${filters.value.tier}|${filters.value.media}`,
    () => {
      if (query.value !== null && query.value.kind !== 'text') void run(query.value)
    },
  )
  if (query.value !== null) void run(query.value)
  onScopeDispose(() => {
    generation += 1
    controller?.abort()
  })

  return { query, hits, status, failure, run, clear, retry }
}

/** Explains a failed search response and what to do next. */
function describeSearchFailure(query: WorkspaceSearchQuery, response: OwnerApiResponse): string {
  switch (response.status) {
    case 401:
      return 'Your session ended. Sign in again to search.'
    case 404:
      return 'That item or image is no longer in the library.'
    case 400:
      return query.kind === 'text'
        ? 'Violet couldn’t search for that. Try different words.'
        : 'Violet couldn’t read this image. Use one under 8 million pixels and 8192 pixels per side.'
    case 413:
      return 'This image is larger than 8 MB. Use a smaller copy or a screenshot.'
    case 415:
      return 'Use a JPEG, PNG, WebP or GIF image.'
    case 429:
      if (query.kind === 'image') {
        return response.retryAfterSeconds === null
          ? 'Another image search is running. Try again in a moment.'
          : `Another image search is running. Try again in ${response.retryAfterSeconds} seconds.`
      }
      return describeAuthFailure(response)
    case 503:
      return 'Search is busy or unavailable. Try again shortly.'
    default:
      return describeAuthFailure(response)
  }
}

/** Tells a request cut off by `AbortSignal.timeout` apart from one aborted on purpose. */
function isTimeoutError(error: unknown): boolean {
  return (
    typeof error === 'object' && error !== null && 'name' in error && error.name === 'TimeoutError'
  )
}
