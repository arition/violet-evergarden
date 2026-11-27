import type { APIRequestContext, PlaywrightWorkerArgs } from '@playwright/test'
import type { RecordedBotCall } from './stack/fakeServices.ts'
import type { StackState } from './stackState.ts'
import { eventually, expect } from './stackTest.ts'

/** An inline keyboard button as the bot sends it. */
export interface InlineButton {
  text: string
  url?: string
  callback_data?: string
}

/** A message the bot sent, as the fake reported it back to the app. */
export interface BotMessage {
  message_id: number
  date: number
  chat: { id: number; type: string }
  from: { id: number; is_bot: boolean }
  text: string
  reply_markup?: { inline_keyboard?: InlineButton[][]; force_reply?: boolean }
}

/** A `sendMessage` call with the message it produced. */
export interface BotReply {
  seq: number
  replyTo: number | undefined
  chatId: number
  message: BotMessage
}

/**
 * Drives the fake Bot API: queues updates as Telegram would deliver them to the app's poller and
 * reads the replies the app sent back.
 */
export class TelegramFake {
  private nextMessageId = 1 + Math.floor(Math.random() * 500)
  private readonly control: APIRequestContext
  private readonly stack: StackState

  private constructor(control: APIRequestContext, stack: StackState) {
    this.control = control
    this.stack = stack
  }

  /** Opens a client bound to the running stack's fake control port. */
  static async open(playwright: PlaywrightWorkerArgs['playwright'], stack: StackState) {
    const control = await playwright.request.newContext({
      baseURL: stack.controlUrl,
      storageState: { cookies: [], origins: [] },
    })
    return new TelegramFake(control, stack)
  }

  /** Disposes the underlying Playwright request context. */
  async dispose() {
    await this.control.dispose()
  }

  /** Registers bytes the app can fetch with `getFile` and the file download route. */
  async uploadFile(bytes: Buffer, extension: string) {
    const response = await this.control.post('/telegram/files', {
      data: { base64: bytes.toString('base64'), extension },
    })
    expect(response.status()).toBe(200)
    return (await response.json()) as { fileId: string; fileUniqueId: string; size: number }
  }

  /** The sequence number of the latest recorded bot call, to read only later replies. */
  async lastSeq(): Promise<number> {
    const calls = await this.calls(0)
    return calls.at(-1)?.seq ?? 0
  }

  /** Returns Bot API calls recorded after sequence number `after`. */
  async calls(after: number): Promise<RecordedBotCall[]> {
    const response = await this.control.get(`/telegram/calls?after=${after}`)
    expect(response.status()).toBe(200)
    return (await response.json()) as RecordedBotCall[]
  }

  /** Messages the bot sent after `after`, oldest first. */
  async replies(after: number): Promise<BotReply[]> {
    return (await this.calls(after))
      .filter((call) => call.method === 'sendMessage')
      .map((call) => ({
        seq: call.seq,
        replyTo: (call.body.reply_parameters as { message_id?: number } | undefined)?.message_id,
        chatId: Number(call.body.chat_id),
        message: call.result as BotMessage,
      }))
  }

  /**
   * Waits until the bot has replied to one message `count` times and returns those replies.
   * Result lists arrive as several messages, so callers say how many to expect at least.
   */
  async waitForReplies(after: number, replyTo: number, count = 1): Promise<BotReply[]> {
    return eventually(
      async () => (await this.replies(after)).filter((reply) => reply.replyTo === replyTo),
      (replies) => replies.length >= count,
      { timeoutMs: 90_000, message: `The bot sent fewer than ${count} replies to ${replyTo}.` },
    )
  }

  /** Waits until the app's poller confirmed every queued update. */
  async waitUntilDelivered() {
    await eventually(
      async () => {
        const response = await this.control.get('/telegram/pending')
        return ((await response.json()) as { pending: number }).pending
      },
      (pending) => pending === 0,
      { timeoutMs: 60_000, message: 'The app did not confirm the queued updates.' },
    )
  }

  /** Builds a private-chat message from a Telegram user, with a fresh message ID. */
  message(fields: Record<string, unknown>, fromId = this.stack.telegramOwnerId) {
    return {
      message_id: this.nextMessageId++,
      date: Math.floor(Date.now() / 1000),
      from: {
        id: fromId,
        is_bot: false,
        first_name: fromId === this.stack.telegramOwnerId ? 'Owner' : 'Stranger',
      },
      chat: { id: fromId, type: 'private', first_name: 'Owner' },
      ...fields,
    }
  }

  /** Queues a message update and returns the message, so tests can reply to it later. */
  async sendMessage(fields: Record<string, unknown>, fromId?: number) {
    const message = this.message(fields, fromId)
    const response = await this.control.post('/telegram/updates', { data: { message } })
    expect(response.status()).toBe(200)
    return message
  }

  /** Taps an inline button on a message the bot sent, as the owner. */
  async tap(message: BotMessage, label: string, fromId = this.stack.telegramOwnerId) {
    const button = buttonsOf(message).find((candidate) => candidate.text === label)
    expect(button?.callback_data, `No "${label}" button on "${message.text}"`).toBeTruthy()
    const response = await this.control.post('/telegram/updates', {
      data: {
        callback_query: {
          id: `callback-${message.message_id}-${Math.random().toString(36).slice(2)}`,
          from: { id: fromId, is_bot: false, first_name: 'Owner' },
          chat_instance: 'e2e-private-chat',
          message,
          data: button!.callback_data,
        },
      },
    })
    expect(response.status()).toBe(200)
  }
}

/** All inline buttons on a bot message, row by row. */
export function buttonsOf(message: BotMessage): InlineButton[] {
  return message.reply_markup?.inline_keyboard?.flat() ?? []
}

/** The URL of a link button, such as `View Snapshot`. */
export function buttonUrl(message: BotMessage, label: string): string | undefined {
  return buttonsOf(message).find((button) => button.text === label)?.url
}
