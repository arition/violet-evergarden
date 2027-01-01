import { beforeEach, describe, expect, it } from 'vitest'
import { fakeBrowser } from 'wxt/testing/fake-browser'
import { isBackgroundRequest, requestTabStatus } from './backgroundMessages'
import type { BackgroundReply } from './backgroundMessages'
import type { CurrentTabStatus, ExtensionStatus } from './extensionStatus'

describe('isBackgroundRequest', () => {
  it.each([0, 1, 42, Number.MAX_SAFE_INTEGER])('accepts tab/status for tab %s', (tabId) => {
    expect(isBackgroundRequest({ type: 'tab/status', tabId })).toBe(true)
  })

  it.each([
    ['a negative ID', -1],
    ['a fraction', 1.5],
    ['NaN', Number.NaN],
    ['infinity', Number.POSITIVE_INFINITY],
    ['an unsafe integer', Number.MAX_SAFE_INTEGER + 1],
    ['a numeric string', '3'],
    ['null', null],
    ['a missing ID', undefined],
  ])('refuses tab/status with %s', (_label, tabId) => {
    expect(isBackgroundRequest({ type: 'tab/status', tabId })).toBe(false)
  })

  it('accepts metrics/reset', () => {
    expect(isBackgroundRequest({ type: 'metrics/reset' })).toBe(true)
  })

  it('refuses unknown types, missing types and non-objects', () => {
    expect(isBackgroundRequest({ type: 'metrics/delete' })).toBe(false)
    expect(isBackgroundRequest({ type: 'toString' })).toBe(false)
    expect(isBackgroundRequest({})).toBe(false)
    expect(isBackgroundRequest('metrics/reset')).toBe(false)
    expect(isBackgroundRequest(null)).toBe(false)
  })
})

describe('requestTabStatus', () => {
  beforeEach(() => {
    fakeBrowser.reset()
  })

  it('returns the tab status from a tab/status background reply', async () => {
    const tabStatus: CurrentTabStatus = {
      tabId: 7,
      host: 'example.com',
      effectiveRule: null,
      exactHostRule: null,
      capture: 'pages-and-images',
      progress: { phase: 'observing', imagesCaptured: 0 },
    }
    fakeBrowser.runtime.onMessage.addListener((message, _sender, sendResponse) => {
      expect(message).toEqual({ type: 'tab/status', tabId: 7 })
      sendResponse({
        status: {} as ExtensionStatus,
        problem: null,
        retryAfterSeconds: null,
        tabStatus,
      } satisfies BackgroundReply)
      return true
    })

    await expect(requestTabStatus(7)).resolves.toEqual(tabStatus)
  })

  it('returns null when the background omits tabStatus', async () => {
    fakeBrowser.runtime.onMessage.addListener((_message, _sender, sendResponse) => {
      sendResponse({
        status: {} as ExtensionStatus,
        problem: null,
        retryAfterSeconds: null,
      } satisfies BackgroundReply)
      return true
    })

    await expect(requestTabStatus(99)).resolves.toBeNull()
  })
})
