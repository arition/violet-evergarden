import { createServer } from 'node:http'
import type { AddressInfo } from 'node:net'
import { chromium, type Browser, type Route } from 'playwright'
import {
  DestinationRejected,
  type PublicLoad,
  type PublicResponse,
  maxDocumentBytes,
  maxRequests,
  parsePublicUrl,
} from './public-http.js'

const maxAssetConcurrency = 6
const maxScreenshotBytes = 8 * 1024 * 1024
const viewport = { width: 1280, height: 800 }
const allowedHeaders = [
  'content-type',
  'content-security-policy',
  'access-control-allow-origin',
  'cross-origin-resource-policy',
  'x-content-type-options',
] as const
const resourceTypes = new Set(['stylesheet', 'script', 'image', 'font', 'xhr', 'fetch'])

/** DOM and visual output sent back to the backend for offline archiving. */
export type RenderedSnapshot = { effectiveUrl: string; html: string; visualSnapshot?: string }

/** Renders an anonymous page; only the validating HTTP transport can get a response from the network. */
export async function renderPage(
  url: URL,
  isVisualRequested: boolean,
  load: PublicLoad,
  signal: AbortSignal,
): Promise<RenderedSnapshot> {
  const document = await load(url, true, signal)
  if (
    document.status !== 200 ||
    !/^(?:text\/html|application\/xhtml\+xml)(?:\s*;|$)/i.test(
      document.headers['content-type'] ?? '',
    )
  ) {
    throw new Error('Expected a successful HTML response')
  }
  // Both offline mode and a deny-only proxy backstop routing (which does not cover every browser protocol).
  const sink = createServer((_, response) => {
    response.writeHead(403, { connection: 'close' }).end()
  })
  sink.on('connect', (_, socket) => socket.destroy())
  sink.maxConnections = 8
  await new Promise<void>((resolve, reject) =>
    sink.listen(0, '127.0.0.1', resolve).once('error', reject),
  )
  const closed = new AbortController()
  let browser: Browser | undefined
  let blockedNavigation: DestinationRejected | undefined
  const stopBrowser = () => {
    void browser?.close().catch(() => {})
  }
  signal.addEventListener('abort', stopBrowser, { once: true })
  try {
    signal.throwIfAborted()
    browser = await chromium.launch({
      chromiumSandbox: true,
      timeout: 5_000,
      proxy: {
        server: `http://127.0.0.1:${(sink.address() as AddressInfo).port}`,
        bypass: '<-loopback>',
      },
      args: [
        '--host-resolver-rules=MAP * ~NOTFOUND',
        '--disable-quic',
        '--force-webrtc-ip-handling-policy=disable_non_proxied_udp',
      ],
    })
    signal.throwIfAborted()
    const context = await browser.newContext({
      acceptDownloads: false,
      offline: true,
      serviceWorkers: 'block',
      viewport,
    })
    await context.routeWebSocket('**/*', (socket) => socket.close())
    const page = await context.newPage()
    let hasDeliveredNavigation = false
    const serveAsset = createAssetHandler(load, AbortSignal.any([signal, closed.signal]))
    await context.route('**/*', async (route) => {
      let isMainNavigation = false
      try {
        const request = route.request()
        if (request.method() !== 'GET' || request.frame() !== page.mainFrame()) {
          await route.abort()
          return
        }
        isMainNavigation = request.isNavigationRequest()
        const target = parsePublicUrl(request.url())
        if (isMainNavigation) {
          if (hasDeliveredNavigation || target.href !== document.url.href) {
            await route.abort()
            return
          }
          hasDeliveredNavigation = true
          await fulfill(route, document)
          return
        }
        if (!resourceTypes.has(request.resourceType())) {
          await route.abort()
          return
        }
        await serveAsset(route, target)
      } catch (error) {
        if (isMainNavigation && error instanceof DestinationRejected) blockedNavigation = error
        // A blocked dependency does not block the snapshot. Never continue the browser's request.
        await route.abort().catch(() => {})
      }
    })
    await page.goto(document.url.href, { waitUntil: 'load', timeout: 9_000 })
    await page.waitForTimeout(250)

    const session = await context.newCDPSession(page)
    const { frameTree } = await session.send('Page.getFrameTree')
    const { executionContextId } = await session.send('Page.createIsolatedWorld', {
      frameId: frameTree.frame.id,
      worldName: 'violet-snapshot',
    })
    // The site's JavaScript cannot override the DOM and encoding primitives in this world.
    const { result } = await session.send('Runtime.evaluate', {
      expression: `(${readPage.toString()})(${maxDocumentBytes})`,
      contextId: executionContextId,
      returnByValue: true,
    })
    const snapshot = result.value as ReturnType<typeof readPage>
    if (!snapshot || Buffer.byteLength(snapshot.html) > maxDocumentBytes)
      throw new Error('DOM exceeded the capture size limit')

    let visualSnapshot: string | undefined
    if (isVisualRequested) {
      const { width, height } = snapshot
      if (
        !Number.isSafeInteger(width) ||
        !Number.isSafeInteger(height) ||
        width < 1 ||
        height < 1 ||
        width > 4096 ||
        height > 12_000 ||
        width * height > 16_000_000
      )
        throw new Error('Page too large for a full-page screenshot')
      const png = await page.screenshot({
        type: 'png',
        fullPage: true,
        clip: { x: 0, y: 0, width, height },
        timeout: 4_000,
        scale: 'css',
        animations: 'disabled',
      })
      if (png.byteLength > maxScreenshotBytes)
        throw new Error('Screenshot exceeded the capture size limit')
      visualSnapshot = png.toString('base64')
    }
    if (blockedNavigation) throw blockedNavigation
    return { effectiveUrl: document.url.href, html: snapshot.html, visualSnapshot }
  } catch (error) {
    throw blockedNavigation ?? error
  } finally {
    closed.abort()
    signal.removeEventListener('abort', stopBrowser)
    await browser?.close().catch(() => {})
    await new Promise<void>((resolve) => sink.close(() => resolve()))
  }
}

/** Queues supported requests for one capture and holds each slot until Chromium gets the response. */
function createAssetHandler(load: PublicLoad, signal: AbortSignal) {
  // The document took at least one request. The transport also counts any redirects.
  let remainingAssets = maxRequests - 1
  let active = 0
  const waiting: { resolve: () => void; reject: (reason: unknown) => void }[] = []
  signal.addEventListener(
    'abort',
    () => {
      for (const waiter of waiting.splice(0)) waiter.reject(signal.reason)
    },
    { once: true },
  )

  return async (route: Route, target: URL): Promise<void> => {
    signal.throwIfAborted()
    if (remainingAssets <= 0) return route.abort()
    remainingAssets--
    if (active < maxAssetConcurrency) active++
    else await new Promise<void>((resolve, reject) => waiting.push({ resolve, reject }))

    try {
      signal.throwIfAborted()
      await fulfill(route, await load(target, false, signal))
    } finally {
      // Hand the slot directly to the oldest waiter so a new request can't take it first.
      const next = waiting.shift()
      if (next) next.resolve()
      else active--
    }
  }
}

/** Delivers just the status, content, and selected security headers; credentials and redirects never reach Chromium. */
async function fulfill(route: Route, origin: PublicResponse): Promise<void> {
  const headers: Record<string, string> = {}
  for (const header of allowedHeaders) {
    const value = origin.headers[header]
    if (typeof value === 'string') headers[header] = value
  }
  await route.fulfill({ status: origin.status, headers, body: origin.body })
}

/** Runs inside Chromium's isolated world; limits serialization before returning DOM content to Node. */
function readPage(maxBytes: number): { html: string; width: number; height: number } | null {
  const root = document.documentElement
  if (!root) return null
  const pending: [Node, number][] = [[root, 1]]
  let nodes = 0
  let chars = 0
  while (pending.length) {
    const [node, depth] = pending.pop()!
    if (++nodes > 8_000 || depth > 64) return null
    for (let child = node.lastChild; child; child = child.previousSibling) {
      if (pending.length + nodes >= 8_000) return null
      pending.push([child, depth + 1])
    }
    if (node instanceof HTMLTemplateElement) pending.push([node.content, depth + 1])
    chars += node.nodeName.length * 2 + (node.nodeValue?.length ?? 0) + 5
    if (node instanceof Element) {
      for (const { name, value } of node.attributes) {
        chars += name.length + value.length + 4
      }
    }
    if (chars > maxBytes) return null
  }
  const html = '<!doctype html>\n' + root.outerHTML
  return new TextEncoder().encode(html).byteLength <= maxBytes
    ? {
        html,
        width: Math.max(
          root.scrollWidth,
          root.offsetWidth,
          root.clientWidth,
          document.body?.scrollWidth ?? 0,
          document.body?.offsetWidth ?? 0,
        ),
        height: Math.max(
          root.scrollHeight,
          root.offsetHeight,
          root.clientHeight,
          document.body?.scrollHeight ?? 0,
          document.body?.offsetHeight ?? 0,
        ),
      }
    : null
}
