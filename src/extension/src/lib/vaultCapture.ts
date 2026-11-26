import { browser } from 'wxt/browser'
import { formatComparableHost } from './hostAddress'
import {
  maxPageTitleChars,
  maxPassiveImageBytes,
  maxReadableMarkdownChars,
} from './passiveObservation'

/**
 * Limits, messages and the page check for explicit `Vault` saves: the popup's **Save to Vault**
 * and the context menu's **Save Image to Vault**. Both run only from the owner's own click, on
 * the tab the click came from, and neither uses the passive capture settings: a domain muted for
 * passive capture can still be saved on purpose.
 */

/** Most tags one save carries, matching the backend's capture limit. */
export const maxVaultTags = 32
/** Longest tag, matching the backend's curation name limit. */
export const maxVaultTagChars = 256
/** Longest notes text, matching the backend's capture limit. */
export const maxVaultNotesChars = 10_000
/** Largest single-file HTML snapshot in UTF-8 bytes, matching the backend's `MaxHtmlBytes`. */
export const maxHtmlSnapshotBytes = 16 * 1024 * 1024
/** Largest screenshot file, matching the backend's image limit for visual snapshots. */
export const maxVisualSnapshotBytes = 16 * 1024 * 1024

/** Context menu item ID of **Save Image to Vault**. */
export const saveImageMenuId = 'violet-save-image-to-vault'

/** The popup asks the background to save the tab it shows, at the address it shows. */
export interface VaultPageSaveRequest {
  type: 'vault/save-page'
  tabId: number
  url: string
  tags: string[]
  notes: string
}

/**
 * Why an explicit save did not reach the outbox:
 * - `not-connected`: the browser is not paired.
 * - `private-tab`: the tab is in a private or incognito window.
 * - `unsupported-page`: not an `http:` or `https:` page, such as a browser or extension page.
 * - `violet-page`: a page of the paired Violet server itself.
 * - `page-changed`: the tab closed or moved to another address or document during the save.
 * - `page-unavailable`: the browser did not let the extension read the page or frame.
 * - `page-too-large`: the page is too big for a single-file snapshot.
 * - `screenshot-unavailable`: visual snapshots are on, but the browser could not take one.
 * - `screenshot-too-large`: visual snapshots are on, but the page is too big to capture whole.
 * - `image-unreadable`: the page cannot read the image's bytes, for example a cross-origin image
 *   without CORS.
 * - `image-unsupported`: the image is not a JPEG, PNG, WebP or GIF of at most 16 MiB.
 * - `outbox-full` and `capture-too-large`: the outbox refused the capture.
 */
export type VaultSaveProblem =
  | 'not-connected'
  | 'private-tab'
  | 'unsupported-page'
  | 'violet-page'
  | 'page-changed'
  | 'page-unavailable'
  | 'page-too-large'
  | 'screenshot-unavailable'
  | 'screenshot-too-large'
  | 'image-unreadable'
  | 'image-unsupported'
  | 'outbox-full'
  | 'capture-too-large'

/** Outcome of an explicit save. `withScreenshot` says whether a visual snapshot was attached. */
export type VaultSaveReply =
  | { ok: true; withScreenshot: boolean }
  | { ok: false; problem: VaultSaveProblem }

/**
 * Commands from the background to the Vault content script, which it injects into the tab (or
 * the image's frame) only after the owner's click:
 * - `vault/snapshot-page`: serialize the page and extract its readable content.
 * - `vault/read-image`: read the bytes of the `<img>` showing `srcUrl`.
 * - `vault/measure-page`: report the page and viewport size and the scroll position.
 * - `vault/scroll-to`: scroll to a position for one screenshot tile.
 * - `vault/restore-scroll`: scroll back to where the owner was.
 */
export type VaultContentCommand =
  | { type: 'vault/snapshot-page' }
  | { type: 'vault/read-image'; srcUrl: string }
  | { type: 'vault/measure-page' }
  | { type: 'vault/scroll-to'; x: number; y: number }
  | { type: 'vault/restore-scroll' }

/** The page snapshot: where it was taken, its metadata and the single-file HTML. */
export interface PageSnapshotReply {
  url: string
  title: string | null
  canonicalHref: string | null
  readableMarkdown: string | null
  /** Null when the page did not fit `maxHtmlSnapshotBytes`. */
  html: string | null
}

/** Bytes of the selected image, read the way the page could read them. */
export interface ImageReadReply {
  /** Address of the document the image is in. */
  frameUrl: string
  /** That document's `<link rel="canonical">`, resolved but not yet checked. */
  canonicalHref: string | null
  /** Null when the image could not be read. */
  bytes: string | null
  /** The image's web address, or null for `data:` and `blob:` images. */
  imageUrl: string | null
}

/** Sizes in CSS pixels, for planning a full-page screenshot. */
export interface PageMeasurements {
  url: string
  scrollWidth: number
  scrollHeight: number
  /** Visible content area, without scrollbars. */
  viewportWidth: number
  viewportHeight: number
  /** The whole window's inner size, which a visible-tab capture covers, scrollbars included. */
  windowWidth: number
  windowHeight: number
  devicePixelRatio: number
  scrollX: number
  scrollY: number
}

/** Where the page actually scrolled to, which is clamped at its edges. */
export interface ScrollPosition {
  url: string
  scrollX: number
  scrollY: number
}

/** Checks a popup request before the background acts on it. */
export function isVaultPageSaveRequest(message: unknown): message is VaultPageSaveRequest {
  if (typeof message !== 'object' || message === null) {
    return false
  }
  const record = message as Record<string, unknown>
  return (
    record.type === 'vault/save-page' &&
    Number.isInteger(record.tabId) &&
    typeof record.url === 'string' &&
    record.url.length <= 16_384 &&
    Array.isArray(record.tags) &&
    record.tags.length <= maxVaultTags &&
    record.tags.every(
      (tag) => typeof tag === 'string' && tag.length <= maxVaultTagChars && !tag.includes('\0'),
    ) &&
    typeof record.notes === 'string' &&
    record.notes.length <= maxVaultNotesChars &&
    !record.notes.includes('\0')
  )
}

/** Checks a background command before the content script acts on it. */
export function isVaultContentCommand(message: unknown): message is VaultContentCommand {
  if (typeof message !== 'object' || message === null) {
    return false
  }
  const record = message as Record<string, unknown>
  switch (record.type) {
    case 'vault/snapshot-page':
    case 'vault/measure-page':
    case 'vault/restore-scroll':
      return true
    case 'vault/read-image':
      return typeof record.srcUrl === 'string' && record.srcUrl.length > 0
    case 'vault/scroll-to':
      return Number.isFinite(record.x) && Number.isFinite(record.y)
    default:
      return false
  }
}

/** Checks the content script's snapshot reply, including the sizes the backend accepts. */
export function isPageSnapshotReply(value: unknown): value is PageSnapshotReply {
  if (typeof value !== 'object' || value === null) {
    return false
  }
  const record = value as Record<string, unknown>
  return (
    isBoundedString(record.url, 16_384) &&
    isNullableString(record.title, maxPageTitleChars) &&
    isNullableString(record.canonicalHref, 16_384) &&
    isNullableString(record.readableMarkdown, maxReadableMarkdownChars) &&
    isNullableString(record.html, maxHtmlSnapshotBytes)
  )
}

/** Checks the content script's image reply, at most the Base64 of a 16 MiB image. */
export function isImageReadReply(value: unknown): value is ImageReadReply {
  if (typeof value !== 'object' || value === null) {
    return false
  }
  const record = value as Record<string, unknown>
  return (
    isBoundedString(record.frameUrl, 16_384) &&
    isNullableString(record.canonicalHref, 16_384) &&
    isNullableString(record.bytes, Math.ceil(maxPassiveImageBytes / 3) * 4) &&
    isNullableString(record.imageUrl, 16_384)
  )
}

/** Checks the content script's page measurements. */
export function isPageMeasurements(value: unknown): value is PageMeasurements {
  if (typeof value !== 'object' || value === null) {
    return false
  }
  const record = value as Record<string, unknown>
  return (
    isBoundedString(record.url, 16_384) &&
    [
      record.scrollWidth,
      record.scrollHeight,
      record.viewportWidth,
      record.viewportHeight,
      record.windowWidth,
      record.windowHeight,
      record.devicePixelRatio,
      record.scrollX,
      record.scrollY,
    ].every((size) => typeof size === 'number' && Number.isFinite(size) && size >= 0)
  )
}

/** Checks the content script's scroll reply. */
export function isScrollPosition(value: unknown): value is ScrollPosition {
  if (typeof value !== 'object' || value === null) {
    return false
  }
  const record = value as Record<string, unknown>
  return (
    isBoundedString(record.url, 16_384) &&
    typeof record.scrollX === 'number' &&
    Number.isFinite(record.scrollX) &&
    typeof record.scrollY === 'number' &&
    Number.isFinite(record.scrollY)
  )
}

/**
 * Splits the popup's tag field into tags: comma-separated, trimmed, with inner whitespace kept,
 * empty entries and repeats dropped. Returns null when there are more than `maxVaultTags` tags
 * or one is longer than `maxVaultTagChars` or contains NUL.
 */
export function parseVaultTags(input: string): string[] | null {
  const tags = [
    ...new Set(
      input
        .split(',')
        .map((tag) => tag.trim())
        .filter((tag) => tag !== ''),
    ),
  ]
  return tags.length > maxVaultTags ||
    tags.some((tag) => tag.length > maxVaultTagChars || tag.includes('\0'))
    ? null
    : tags
}

/**
 * Decides whether a tab may be saved explicitly. The tab must be the browser's own record: not
 * private (anything but `incognito: false` counts as private), on an `http:` or `https:` page
 * that is not the paired Violet server. Passive capture rules, such as sensitive sites and
 * blocked domains, do not apply to a save the owner asked for.
 */
export function checkExplicitSaveTab(
  tab: { url?: string; incognito?: boolean },
  pairedServerOrigin: string,
): { ok: true; url: string } | { ok: false; problem: VaultSaveProblem } {
  if (tab.incognito !== false) {
    return { ok: false, problem: 'private-tab' }
  }
  let url: URL
  try {
    url = new URL(tab.url ?? '')
  } catch {
    return { ok: false, problem: 'unsupported-page' }
  }
  if (url.protocol !== 'http:' && url.protocol !== 'https:') {
    return { ok: false, problem: 'unsupported-page' }
  }
  if (formatComparableHost(url) === formatComparableHost(new URL(pairedServerOrigin))) {
    return { ok: false, problem: 'violet-page' }
  }
  return { ok: true, url: url.href }
}

/** Sends a request to the background from the popup and waits for its answer. */
export async function requestVaultPageSave(
  request: Omit<VaultPageSaveRequest, 'type'>,
): Promise<VaultSaveReply | null> {
  try {
    const reply = (await browser.runtime.sendMessage({
      type: 'vault/save-page',
      ...request,
    } satisfies VaultPageSaveRequest)) as VaultSaveReply | null | undefined
    return reply ?? null
  } catch {
    return null
  }
}

function isBoundedString(value: unknown, maxChars: number): value is string {
  return typeof value === 'string' && value.length > 0 && value.length <= maxChars
}

function isNullableString(value: unknown, maxChars: number): boolean {
  return value === null || (typeof value === 'string' && value.length <= maxChars)
}
