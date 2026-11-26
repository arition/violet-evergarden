import { mount } from '@vue/test-utils'
import { vi } from 'vitest'
import { createMemoryHistory } from 'vue-router'

/** A canned reply from a stubbed owner auth route. */
export interface StubReply {
  status: number
  json?: unknown
  headers?: Record<string, string>
  /** Lets a slow stub deliver its response even after the client aborted the request, testing stale-response guards. */
  ignoreAbort?: boolean
}

/** A request the app sent to a stubbed route, as the server would see it. */
export interface RecordedRequest {
  method: string
  path: string
  url: string
  headers: Headers
  body: unknown
  /** The body exactly as sent, such as the `Blob` of an image upload. */
  rawBody: RequestInit['body']
  referrerPolicy: RequestInit['referrerPolicy']
  /** Signal passed to `fetch`, so tests can check cancellation or ignore it to simulate races. */
  signal: AbortSignal | null | undefined
}

/** Builds a reply from the request, for answers that depend on the query or arrive later. */
export type StubResponder = (request: RecordedRequest) => StubReply | Promise<StubReply>

/**
 * Replies keyed by `"METHOD /path"`, ignoring any query string. A list replies in order and
 * repeats its last entry.
 */
export type StubRoutes = Record<string, StubReply | StubReply[] | StubResponder>

/**
 * Replaces `fetch` with canned replies for same-origin API routes and records every request. An
 * unknown route fails the test so a missing stub is not mistaken for a server error.
 */
export function stubAuthApi(routes: StubRoutes) {
  const requests: RecordedRequest[] = []
  const callCounts = new Map<string, number>()
  const fetchStub = vi.fn<typeof fetch>(async (input, init = {}) => {
    const url = new URL(String(input), window.location.origin)
    const method = init.method ?? 'GET'
    const key = `${method} ${url.pathname}`
    const body = typeof init.body === 'string' ? JSON.parse(init.body) : undefined
    const request: RecordedRequest = {
      method,
      path: url.pathname,
      url: url.href,
      headers: new Headers(init.headers),
      body,
      rawBody: init.body,
      referrerPolicy: init.referrerPolicy,
      signal: init.signal,
    }
    requests.push(request)
    const replies = routes[key]
    if (replies === undefined) {
      throw new Error(`No stub for ${key}`)
    }
    let reply: StubReply
    if (typeof replies === 'function') {
      reply = await replies(request)
      if (!reply.ignoreAbort) init.signal?.throwIfAborted()
    } else {
      const list = Array.isArray(replies) ? replies : [replies]
      const count = callCounts.get(key) ?? 0
      callCounts.set(key, count + 1)
      reply = list[Math.min(count, list.length - 1)]!
    }
    const headers = new Headers(reply.headers)
    if (reply.json !== undefined) {
      headers.set('Content-Type', 'application/json')
    }
    return new Response(
      reply.json === undefined || reply.status === 204 ? null : JSON.stringify(reply.json),
      { status: reply.status, headers },
    )
  })
  vi.stubGlobal('fetch', fetchStub)
  return { requests }
}

/** Shorthand replies for the session check. */
export const sessionActive: StubReply = { status: 204 }
export const sessionMissing: StubReply = { status: 401 }

/**
 * Loads a fresh copy of the app, so the in-memory session and pairing state start empty,
 * and mounts it at `path` with an in-memory router history.
 */
export async function mountAppAt(path: string) {
  vi.resetModules()
  const { createAppRouter } = await import('@/router')
  const { default: App } = await import('@/App.vue')
  const router = createAppRouter(createMemoryHistory())
  await router.push(path)
  await router.isReady()
  const wrapper = mount(App, { global: { plugins: [router] }, attachTo: document.body })
  return { wrapper, router }
}

/** Marks the page as served over HTTPS, as the real app requires. */
export function stubSecureContext(isSecure = true) {
  vi.stubGlobal('isSecureContext', isSecure)
}

/** Replaces `navigator.credentials` for one test. Undo it with `restoreCredentials()`. */
export function stubCredentials(
  credentials: Partial<Record<'get' | 'create', (options: never) => Promise<unknown>>>,
) {
  Object.defineProperty(navigator, 'credentials', { value: credentials, configurable: true })
}

/** Removes a `navigator.credentials` stub. */
export function restoreCredentials() {
  Reflect.deleteProperty(navigator, 'credentials')
}
