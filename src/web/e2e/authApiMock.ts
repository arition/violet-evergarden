import type { Page, Request } from '@playwright/test'

/** A canned reply for one owner auth route. */
export interface MockReply {
  status: number
  json?: unknown
  headers?: Record<string, string>
}

/** A request the page sent to `/api/auth`, as the server would have received it. */
export interface CapturedRequest {
  method: string
  url: string
  path: string
  headers: Record<string, string>
  body: unknown
}

/** Replies keyed by `"METHOD /path"`. A list replies in order and repeats its last entry. */
export type MockRoutes = Record<string, MockReply | MockReply[]>

/**
 * Answers the page's `/api/auth` requests with synthetic replies and records them. A request
 * without a reply gets `501`, and the test sees it in the captured list.
 */
export async function mockAuthApi(page: Page, routes: MockRoutes): Promise<CapturedRequest[]> {
  const captured: CapturedRequest[] = []
  const callCounts = new Map<string, number>()
  await page.route('**/api/auth/**', async (route) => {
    const request = route.request()
    const url = new URL(request.url())
    const key = `${request.method()} ${url.pathname}`
    captured.push(await capture(request, url))
    const replies = routes[key]
    if (replies === undefined) {
      await route.fulfill({ status: 501 })
      return
    }
    const list = Array.isArray(replies) ? replies : [replies]
    const count = callCounts.get(key) ?? 0
    callCounts.set(key, count + 1)
    const reply = list[Math.min(count, list.length - 1)]!
    await route.fulfill({
      status: reply.status,
      headers: { 'Cache-Control': 'no-store', ...reply.headers },
      contentType: reply.json === undefined ? undefined : 'application/json',
      body: reply.json === undefined ? undefined : JSON.stringify(reply.json),
    })
  })
  return captured
}

/** Records the method, URL, headers and JSON body of an intercepted request. */
async function capture(request: Request, url: URL): Promise<CapturedRequest> {
  const text = request.postData()
  return {
    method: request.method(),
    url: url.href,
    path: url.pathname,
    headers: await request.allHeaders(),
    body: text ? JSON.parse(text) : undefined,
  }
}
