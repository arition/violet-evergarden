import { createServer, type IncomingMessage, type Server, type ServerResponse } from 'node:http'
import { renderPage } from './playwright-capture.js'
import { createPublicLoad, DestinationRejected, parsePublicUrl } from './public-http.js'

const maxRequestBytes = 32 * 1024
const maxReplyBytes = 16 * 1024 * 1024

/** Runs the private snapshot protocol. The slot covers both Chromium launch and shutdown. */
export function createSnapshotServer(createLoad = createPublicLoad): Server {
  let isActive = false
  const server = createServer(
    {
      maxHeaderSize: 8 * 1024,
      headersTimeout: 3_000,
      requestTimeout: 4_000,
      connectionsCheckingInterval: 1_000,
    },
    async (request, response) => {
      if (request.method !== 'POST' || request.url !== '/snapshot') {
        send(response, 404, { error: 'Not found' })
        return
      }
      if (isActive) {
        send(response, 503, { error: 'Renderer busy' })
        return
      }
      if (
        request.headers['content-type']?.split(';', 1)[0]?.trim().toLowerCase() !==
        'application/json'
      ) {
        send(response, 415, { error: 'Expected JSON' })
        return
      }
      isActive = true
      const disconnected = new AbortController()
      response.on('close', () => disconnected.abort())
      request.setTimeout(3_000, () => request.destroy())
      try {
        let body: Awaited<ReturnType<typeof readRequest>>
        try {
          body = await readRequest(request)
        } catch {
          send(response, 400, { error: 'Invalid request' })
          return
        }
        if (!body) {
          send(response, 413, { error: 'Request too large' })
          return
        }
        request.setTimeout(0)
        const signal = AbortSignal.any([disconnected.signal, AbortSignal.timeout(15_000)])
        const result = await renderPage(parsePublicUrl(body.url), body.visual, createLoad(), signal)
        send(response, 200, result)
      } catch (error) {
        if (error instanceof DestinationRejected)
          send(response, 422, { error: 'Destination not allowed' })
        else send(response, 503, { error: 'Snapshot unavailable' })
      } finally {
        isActive = false
      }
    },
  )
  server.maxConnections = 8
  return server
}

/** Checks both declared and streamed request size before decoding the renderer contract. */
async function readRequest(
  request: IncomingMessage,
): Promise<{ url: string; visual: boolean } | null> {
  if (Number(request.headers['content-length']) > maxRequestBytes) return null
  const chunks: Buffer[] = []
  let size = 0
  for await (const chunk of request.iterator({ destroyOnReturn: false }) as AsyncIterable<Buffer>) {
    size += chunk.byteLength
    if (size > maxRequestBytes) return null
    chunks.push(chunk)
  }
  const value = JSON.parse(Buffer.concat(chunks, size).toString('utf8'))
  if (typeof value?.url !== 'string' || typeof value?.visual !== 'boolean')
    throw new Error('Invalid request')
  return { url: value.url, visual: value.visual }
}

/** Closes each private HTTP exchange and does not send origin response bodies as diagnostics. */
function send(response: ServerResponse, status: number, value: object): void {
  if (response.destroyed) return
  let body = JSON.stringify(value)
  if (Buffer.byteLength(body) > maxReplyBytes) {
    status = 503
    body = '{"error":"Snapshot exceeded the response limit"}'
  }
  response.setTimeout(3_000, () => response.destroy())
  response.writeHead(status, {
    'content-type': 'application/json',
    'content-length': Buffer.byteLength(body),
    connection: 'close',
  })
  response.end(body)
}
