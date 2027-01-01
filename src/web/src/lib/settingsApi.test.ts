import { afterEach, describe, expect, it, vi } from 'vitest'
import {
  cancelTelegramPairing,
  readTelegramSettings,
  removeTelegramBot,
  saveTelegramBotToken,
  startTelegramPairing,
  unpairTelegramOwner,
} from '@/lib/settingsApi'
import type { TelegramBotSettingsView, TelegramPairingChallenge } from '@/lib/settingsApi'
import { stubAuthApi } from '@/test/authApp'

const botSettings: TelegramBotSettingsView = {
  management: 'Owner',
  status: 'AwaitingPairing',
  canStoreBotToken: true,
  hasBotToken: true,
  botUsername: 'violet_bot',
  isPaired: false,
  ownerDisplayName: null,
  ownerPairedAt: null,
  pairingExpiresAt: null,
  signedLinksEnabled: false,
}

const pairingChallenge: TelegramPairingChallenge = {
  code: 'Pq7_x-Lm2Vb9Tz4Nc8Rd1Hs6Kf3Wy5Ga0Je_Qu-Xo2Z',
  deepLink: 'https://t.me/violet_bot?start=Pq7_x-Lm2Vb9Tz4Nc8Rd1Hs6Kf3Wy5Ga0Je_Qu-Xo2Z',
  expiresAt: '2026-04-01T12:05:00Z',
  settings: { ...botSettings, pairingExpiresAt: '2026-04-01T12:05:00Z' },
}

describe('Telegram bot settings API', () => {
  afterEach(() => {
    vi.unstubAllGlobals()
  })

  it('sends the bot token as JSON and returns the updated settings', async () => {
    const { requests } = stubAuthApi({
      'PUT /api/auth/telegram/token': { status: 200, json: botSettings },
    })

    const response = await saveTelegramBotToken('123456:secret')

    expect(response.status).toBe(200)
    expect(response.body).toEqual(botSettings)
    expect(requests).toHaveLength(1)
    expect(requests[0]!.body).toEqual({ token: '123456:secret' })
    expect(requests[0]!.headers.get('Content-Type')).toBe('application/json')
  })

  it.each([
    ['GET', '/api/auth/telegram/settings', readTelegramSettings, botSettings],
    ['DELETE', '/api/auth/telegram/token', removeTelegramBot, botSettings],
    ['POST', '/api/auth/telegram/pairing', startTelegramPairing, pairingChallenge],
    ['DELETE', '/api/auth/telegram/pairing', cancelTelegramPairing, botSettings],
    ['DELETE', '/api/auth/telegram/owner', unpairTelegramOwner, botSettings],
  ] as const)(
    'sends %s %s without a body and returns the response payload',
    async (method, path, sendRequest, expectedBody) => {
      const { requests } = stubAuthApi({
        [`${method} ${path}`]: { status: 200, json: expectedBody },
      })

      const response = await sendRequest()

      expect(response.status).toBe(200)
      expect(response.body).toEqual(expectedBody)
      expect(requests).toHaveLength(1)
      expect(requests[0]!.rawBody).toBeUndefined()
      expect(requests[0]!.headers.has('Content-Type')).toBe(false)
    },
  )
})
