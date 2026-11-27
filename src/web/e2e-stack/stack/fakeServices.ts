/**
 * Local stand-in for the Telegram Bot API and an OpenAI-compatible vision and embedding provider.
 * The Compose overlay runs this file in a Node container reachable by the app at
 * `http://fakes:8081`. Tests drive it through a separate control port bound to loopback on the
 * host.
 *
 * It answers the methods Violet calls (`getUpdates`, `getFile`, file downloads, `sendMessage`,
 * `answerCallbackQuery`, chat completions, and embeddings) with the fields Violet reads, and
 * records what the app sent.
 */
import { createHash } from 'node:crypto'
import { createServer } from 'node:http'
import type { IncomingMessage, ServerResponse } from 'node:http'

/** Port the app calls for Bot API and provider requests. */
const servicePort = 8081
/** Port the tests call to queue updates and read what the app sent. */
const controlPort = 8099
/** Longest time one `getUpdates` call is held open, matching Telegram's long polling. */
const maxPollSeconds = 25
/** Dimension of the stand-in embeddings. The overlay configures the app with the same value. */
const embeddingDimensions = 64

/** Text and tags returned for every image, so tests can find captioned Vault items by these words. */
export const visionDescription =
  'Synthetic description from the end-to-end vision stand-in: a vellum card lit by a lantern.'
export const visionTags = ['e2e stand-in', 'vellum lantern']

/** One Bot API call the app made, in the order it arrived. */
export interface RecordedBotCall {
  seq: number
  method: string
  body: Record<string, unknown>
  /** What the fake answered, such as the message it reported as sent. */
  result: unknown
}

/** A file the tests registered for `getFile` and download. */
interface StoredFile {
  path: string
  bytes: Buffer
}

const pendingUpdates: Record<string, unknown>[] = []
const pollWaiters = new Set<() => void>()
const filesById = new Map<string, StoredFile>()
const filesByPath = new Map<string, StoredFile>()
const botCalls: RecordedBotCall[] = []
let nextUpdateId = 1
let nextMessageId = 1000
let nextFileId = 1
let visionCalls = 0
let embeddingCalls = 0

/** The bot's numeric ID is the token prefix, which Violet checks on messages the bot sent. */
function botIdFromToken(token: string): number {
  return Number(token.slice(0, token.indexOf(':')))
}

/** Reads a whole request body. Requests here are small test payloads. */
async function readBody(request: IncomingMessage): Promise<Buffer> {
  const chunks: Buffer[] = []
  for await (const chunk of request) {
    chunks.push(chunk as Buffer)
  }
  return Buffer.concat(chunks)
}

/** Parses a JSON body, treating an empty body as an empty object. */
async function readJson(request: IncomingMessage): Promise<Record<string, unknown>> {
  const body = await readBody(request)
  return body.length === 0 ? {} : (JSON.parse(body.toString('utf8')) as Record<string, unknown>)
}

/** Sends a JSON response with its byte length. */
function sendJson(response: ServerResponse, status: number, value: unknown) {
  const body = Buffer.from(JSON.stringify(value))
  response.writeHead(status, {
    'Content-Type': 'application/json',
    'Content-Length': body.length,
  })
  response.end(body)
}

/** Wraps a Bot API result the way Telegram does. */
function sendBotResult(response: ServerResponse, result: unknown) {
  sendJson(response, 200, { ok: true, result })
}

/**
 * Answers `getUpdates`. An `offset` confirms every earlier update, as in Telegram. Unconfirmed
 * updates are returned at once; otherwise the call waits for a new one or for its timeout.
 */
async function getUpdates(body: Record<string, unknown>, response: ServerResponse) {
  const offset = typeof body.offset === 'number' ? body.offset : null
  if (offset !== null) {
    while (pendingUpdates.length > 0 && (pendingUpdates[0]!.update_id as number) < offset) {
      pendingUpdates.shift()
    }
  }
  const limit = typeof body.limit === 'number' ? body.limit : 100
  const timeoutSeconds = Math.min(
    typeof body.timeout === 'number' ? body.timeout : 0,
    maxPollSeconds,
  )
  if (pendingUpdates.length === 0 && timeoutSeconds > 0) {
    await new Promise<void>((resolve) => {
      const timer = setTimeout(done, timeoutSeconds * 1000)
      function done() {
        clearTimeout(timer)
        pollWaiters.delete(done)
        resolve()
      }
      pollWaiters.add(done)
    })
  }
  sendBotResult(response, pendingUpdates.slice(0, limit))
}

/** Builds the message Telegram would report for a bot reply in a private chat. */
function sentMessage(token: string, body: Record<string, unknown>) {
  const chatId = Number(body.chat_id)
  return {
    message_id: nextMessageId++,
    date: Math.floor(Date.now() / 1000),
    chat: { id: chatId, type: 'private', first_name: 'Owner' },
    from: {
      id: botIdFromToken(token),
      is_bot: true,
      first_name: 'Violet',
      username: 'violet_e2e_bot',
    },
    text: body.text,
    ...(body.reply_markup === undefined ? {} : { reply_markup: body.reply_markup }),
  }
}

/** Handles `/bot<token>/<method>` and `/file/bot<token>/<path>` requests from the app. */
async function handleBotApi(request: IncomingMessage, response: ServerResponse, url: URL) {
  const file = /^\/file\/bot([^/]+)\/(.+)$/.exec(url.pathname)
  if (file !== null) {
    const stored = filesByPath.get(file[2]!)
    if (stored === undefined) {
      sendJson(response, 404, { ok: false, error_code: 404, description: 'Not Found' })
      return
    }
    response.writeHead(200, {
      'Content-Type': 'application/octet-stream',
      'Content-Length': stored.bytes.length,
    })
    response.end(stored.bytes)
    return
  }
  const call = /^\/bot([^/]+)\/([A-Za-z]+)$/.exec(url.pathname)
  if (call === null) {
    sendJson(response, 404, { ok: false, error_code: 404, description: 'Not Found' })
    return
  }
  const [, token, method] = call as unknown as [string, string, string]
  const body = await readJson(request)
  let result: unknown
  switch (method) {
    case 'getUpdates':
      await getUpdates(body, response)
      return
    case 'getFile': {
      const stored = filesById.get(String(body.file_id))
      if (stored === undefined) {
        sendJson(response, 400, {
          ok: false,
          error_code: 400,
          description: 'Bad Request: invalid file_id',
        })
        return
      }
      result = {
        file_id: body.file_id,
        file_unique_id: `unique-${String(body.file_id)}`,
        file_size: stored.bytes.length,
        file_path: stored.path,
      }
      break
    }
    case 'sendMessage':
      result = sentMessage(token, body)
      break
    case 'answerCallbackQuery':
      result = true
      break
    default:
      sendJson(response, 404, {
        ok: false,
        error_code: 404,
        description: 'Not Found: method not found',
      })
      return
  }
  botCalls.push({ seq: botCalls.length + 1, method, body, result })
  sendBotResult(response, result)
}

/** Hashes words into a fixed-size vector, so texts that share words point the same way. */
function embedText(text: string): number[] {
  const vector = Array.from({ length: embeddingDimensions }, () => 0)
  // A constant component keeps every vector non-zero, which Violet requires.
  vector[0] = 1
  for (const word of text.toLowerCase().match(/[\p{L}\p{N}]+/gu) ?? []) {
    const digest = createHash('sha256').update(word).digest()
    vector[1 + (digest[0]! % (embeddingDimensions - 1))]! += 1
  }
  const length = Math.hypot(...vector)
  return vector.map((value) => value / length)
}

/** Handles the OpenAI-compatible `chat/completions` and `embeddings` routes. */
async function handleProvider(request: IncomingMessage, response: ServerResponse, url: URL) {
  const body = await readJson(request)
  if (url.pathname === '/v1/chat/completions') {
    visionCalls += 1
    sendJson(response, 200, {
      id: `chatcmpl-e2e-${visionCalls}`,
      object: 'chat.completion',
      model: body.model,
      choices: [
        {
          index: 0,
          finish_reason: 'stop',
          message: {
            role: 'assistant',
            content: JSON.stringify({ description: visionDescription, tags: visionTags }),
          },
        },
      ],
    })
    return
  }
  if (url.pathname === '/v1/embeddings') {
    embeddingCalls += 1
    const inputs = Array.isArray(body.input) ? body.input.map(String) : [String(body.input)]
    sendJson(response, 200, {
      object: 'list',
      model: body.model,
      data: inputs.map((input, index) => ({
        object: 'embedding',
        index,
        embedding: embedText(input),
      })),
    })
    return
  }
  sendJson(response, 404, { error: { message: 'Unknown route' } })
}

/** Routes the control API the tests use. */
async function handleControl(request: IncomingMessage, response: ServerResponse, url: URL) {
  if (request.method === 'POST' && url.pathname === '/telegram/files') {
    const body = await readJson(request)
    const fileId = `e2e-file-${nextFileId++}`
    const extension = typeof body.extension === 'string' ? body.extension : 'bin'
    const bytes = Buffer.from(String(body.base64), 'base64')
    const stored: StoredFile = { path: `documents/${fileId}.${extension}`, bytes }
    filesById.set(fileId, stored)
    filesByPath.set(stored.path, stored)
    sendJson(response, 200, { fileId, fileUniqueId: `unique-${fileId}`, size: bytes.length })
    return
  }
  if (request.method === 'POST' && url.pathname === '/telegram/updates') {
    const update = { ...(await readJson(request)), update_id: nextUpdateId++ }
    pendingUpdates.push(update)
    // Each waiter removes itself; deleting the current entry is safe while iterating a Set.
    for (const wake of pollWaiters) {
      wake()
    }
    sendJson(response, 200, { updateId: update.update_id })
    return
  }
  if (request.method === 'GET' && url.pathname === '/telegram/calls') {
    const after = Number(url.searchParams.get('after') ?? '0')
    sendJson(
      response,
      200,
      botCalls.filter((call) => call.seq > after),
    )
    return
  }
  if (request.method === 'GET' && url.pathname === '/telegram/pending') {
    sendJson(response, 200, { pending: pendingUpdates.length })
    return
  }
  if (request.method === 'GET' && url.pathname === '/provider/calls') {
    sendJson(response, 200, { vision: visionCalls, embeddings: embeddingCalls })
    return
  }
  sendJson(response, 404, { error: 'Unknown control route' })
}

/** Starts a server whose handler errors become a 500 instead of a crash. */
function listen(
  port: number,
  handle: (request: IncomingMessage, response: ServerResponse, url: URL) => Promise<void>,
) {
  createServer((request, response) => {
    const url = new URL(request.url ?? '/', 'http://fakes')
    handle(request, response, url).catch((error: unknown) => {
      console.error(error)
      if (!response.headersSent) {
        sendJson(response, 500, { error: 'Fake service failure' })
      }
    })
  }).listen(port, '0.0.0.0')
}

// Only start servers when run as the container entry point, not when tests import the constants.
if (process.argv[1]?.endsWith('fakeServices.ts')) {
  listen(servicePort, (request, response, url) =>
    url.pathname.startsWith('/v1/')
      ? handleProvider(request, response, url)
      : handleBotApi(request, response, url),
  )
  listen(controlPort, handleControl)
  console.log(`Fake services on ${servicePort}, control on ${controlPort}`)
}
