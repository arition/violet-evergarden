import { defaultPassiveCaptureThresholds } from './passiveCapturePolicy'
import type { PassiveCaptureDecision, PassiveCaptureThresholds } from './passiveCapturePolicy'

/**
 * Limits and runtime messages shared by the passive observer content script and the
 * background. The content script reports what the owner read or looked at; the background
 * decides whether it may, checks the tab again and queues the capture.
 */

/** Default active time on one route before its readable content is captured. */
export const passiveDwellMs = defaultPassiveCaptureThresholds.pageDwellMs
/** Default smallest natural and rendered width and height of a captured viewport image, in CSS pixels. */
export const minPassiveImageSidePx = defaultPassiveCaptureThresholds.minImageSidePx
/** Default time an image must stay in view, without a break, before it is captured. */
export const passiveImageVisibleMs = defaultPassiveCaptureThresholds.imageVisibleMs
/** Default share of an image's area, from 0 to 1, that must be inside the viewport to count as in view. */
export const passiveImageVisibleRatio = defaultPassiveCaptureThresholds.imageVisiblePercent / 100
/** Default maximum viewport images captured on one route. */
export const maxImagesPerRoute = defaultPassiveCaptureThresholds.maxImagesPerRoute

/** Largest image the observer reads, matching the backend's `MaxImageBytes`. */
export const maxPassiveImageBytes = 16 * 1024 * 1024
/** Most `<img>` elements watched in one document, so huge feeds cannot grow the work forever. */
export const maxWatchedImages = 1_000
/** Time allowed for reading one image's bytes. */
export const imageReadTimeoutMs = 15_000
/** Largest Markdown body, matching the backend's `MaxMarkdownChars`. */
export const maxReadableMarkdownChars = 1_048_576
/** Longest title, matching the backend's `MaxTitleChars`. */
export const maxPageTitleChars = 4096
/** Pages with more elements than this are captured without readable content. */
export const maxReadableElements = 30_000

/** Longest address accepted in a message before clean-up shortens or refuses it. */
const maxMessageUrlChars = 16_384
/** Longest Base64 text for an image of `maxPassiveImageBytes`. */
const maxImageBase64Chars = Math.ceil(maxPassiveImageBytes / 3) * 4

/** What the observer may do in its tab: nothing, pages only, or pages and viewport images. */
export type PassiveObservationMode = PassiveCaptureDecision['capture']

/**
 * Messages from the passive observer content script to the background:
 * - `passive/hello`: the observer started in a page and asks to begin a session.
 * - `passive/check`: the page moved to another route, or came back into view.
 * - `passive/page`: the owner read the route for the dwell time; carries its readable content.
 * - `passive/image`: an image stayed in view long enough; carries its bytes as Base64.
 */
export type PassiveContentRequest =
  | { type: 'passive/hello'; url: string }
  | { type: 'passive/check'; sessionId: string; url: string }
  | {
      type: 'passive/page'
      sessionId: string
      url: string
      canonicalUrl: string | null
      title: string | null
      readableMarkdown: string | null
    }
  | {
      type: 'passive/image'
      sessionId: string
      pageUrl: string
      canonicalPageUrl: string | null
      title: string | null
      imageUrl: string | null
      bytes: string
    }

/**
 * The background's answer to every observer request: what the observer may do from now on.
 * `queued` says whether a page or image capture was stored in the outbox. An active reply also
 * carries the owner's current capture thresholds, read with the same settings as the decision,
 * because the observer never reads extension storage itself.
 */
export type PassiveSessionReply =
  | { capture: 'none'; queued: boolean }
  | {
      capture: 'pages' | 'pages-and-images'
      sessionId: string
      queued: boolean
      thresholds: PassiveCaptureThresholds
    }

/**
 * Messages from the background to an observer:
 * - `passive/policy`: the owner's settings or the tab changed; `none` stops the observer.
 * - `passive/ping`: asks a running observer to start a new session, after the background restarted.
 */
export type PassiveBackgroundCommand =
  | { type: 'passive/policy'; sessionId: string; capture: PassiveObservationMode }
  | { type: 'passive/ping' }

const observationModes = new Set<PassiveObservationMode>(['none', 'pages', 'pages-and-images'])

/** Checks the shape and size of an observer request before the background reads it. */
export function isPassiveContentRequest(message: unknown): message is PassiveContentRequest {
  if (typeof message !== 'object' || message === null) {
    return false
  }
  const record = message as Record<string, unknown>
  switch (record.type) {
    case 'passive/hello':
      return isMessageUrl(record.url)
    case 'passive/check':
      return isSessionId(record.sessionId) && isMessageUrl(record.url)
    case 'passive/page':
      return (
        isSessionId(record.sessionId) &&
        isMessageUrl(record.url) &&
        isNullable(record.canonicalUrl, isMessageUrl) &&
        isNullable(record.title, (value) => isBoundedText(value, maxPageTitleChars)) &&
        isNullable(record.readableMarkdown, (value) =>
          isBoundedText(value, maxReadableMarkdownChars),
        )
      )
    case 'passive/image':
      return (
        isSessionId(record.sessionId) &&
        isMessageUrl(record.pageUrl) &&
        isNullable(record.canonicalPageUrl, isMessageUrl) &&
        isNullable(record.title, (value) => isBoundedText(value, maxPageTitleChars)) &&
        isNullable(record.imageUrl, isMessageUrl) &&
        isBoundedText(record.bytes, maxImageBase64Chars)
      )
    default:
      return false
  }
}

/** Checks a background command before the observer acts on it. */
export function isPassiveBackgroundCommand(message: unknown): message is PassiveBackgroundCommand {
  if (typeof message !== 'object' || message === null) {
    return false
  }
  const record = message as Record<string, unknown>
  if (record.type === 'passive/ping') {
    return true
  }
  return (
    record.type === 'passive/policy' &&
    isSessionId(record.sessionId) &&
    observationModes.has(record.capture as PassiveObservationMode)
  )
}

function isSessionId(value: unknown): value is string {
  return typeof value === 'string' && value.length > 0 && value.length <= 64
}

function isMessageUrl(value: unknown): value is string {
  return typeof value === 'string' && value.length > 0 && value.length <= maxMessageUrlChars
}

function isBoundedText(value: unknown, maxChars: number): value is string {
  return typeof value === 'string' && value.length <= maxChars
}

function isNullable(value: unknown, check: (value: unknown) => boolean): boolean {
  return value === null || check(value)
}
