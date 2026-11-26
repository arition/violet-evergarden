import type { LibraryItemSummary } from '@/lib/libraryApi'

const captureDateFormat = new Intl.DateTimeFormat(undefined, { dateStyle: 'medium' })

/** The visible name of an item: its title, else its site, else a generic label for its kind. */
export function describeItemTitle(item: LibraryItemSummary): string {
  const title = item.title?.trim()
  if (title) return title
  if (item.domain) return item.domain
  return item.kind === 'Image' ? 'Untitled image' : 'Untitled page'
}

/**
 * Text alternative for an item's preview. An image item's preview is the content itself, so it
 * gets a description. A webpage's lead image sits next to the page title and gets none.
 */
export function describePreviewAlt(item: LibraryItemSummary): string {
  if (item.kind !== 'Image') return ''
  const title = item.title?.trim()
  if (title) return title
  return item.domain ? `Image from ${item.domain}` : 'Captured image'
}

/** Formats an ISO timestamp as a short local date. */
export function formatLibraryDate(value: string): string {
  const time = Date.parse(value)
  return Number.isNaN(time) ? '' : captureDateFormat.format(time)
}
