import { Readability } from '@mozilla/readability'
import TurndownService from 'turndown'
import { sanitizeCaptureUrl } from '@/lib/captureUrl'
import {
  maxPageTitleChars,
  maxReadableElements,
  maxReadableMarkdownChars,
} from '@/lib/passiveObservation'

/** What passive capture keeps from a page: its title, canonical link and readable Markdown. */
export interface ReadablePage {
  title: string | null
  /** The page's `<link rel="canonical">`, resolved but not yet checked; the background decides. */
  canonicalHref: string | null
  readableMarkdown: string | null
}

/**
 * Elements removed from the copy before extraction. Form controls and editable regions can hold
 * what the owner typed, and embedded frames, scripts and media are not readable text.
 */
const excludedSelector = [
  'input',
  'textarea',
  'select',
  'option',
  'datalist',
  'button',
  'output',
  '[contenteditable]:not([contenteditable="false" i])',
  'script',
  'noscript',
  'template',
  'iframe',
  'frame',
  'object',
  'embed',
  'canvas',
].join(',')

/**
 * Extracts the readable article from a page with Mozilla Readability and converts it to
 * Markdown. The live page is never changed: Readability works on a copy, with form controls
 * and editable regions removed first. Links and images keep only addresses that pass
 * `sanitizeCaptureUrl`. Pages with more than `maxReadableElements` elements, or with no
 * article Readability recognizes, come back with `readableMarkdown: null`.
 */
export function extractReadablePage(doc: Document): ReadablePage {
  const title = readPageTitle(doc)
  const canonicalHref = findCanonicalHref(doc)
  if (doc.getElementsByTagName('*').length > maxReadableElements) {
    return { title, canonicalHref, readableMarkdown: null }
  }
  const copy = doc.cloneNode(true) as Document
  for (const element of copy.querySelectorAll(excludedSelector)) {
    element.remove()
  }
  let article: { content: HTMLElement | null | undefined } | null
  try {
    article = new Readability<HTMLElement>(copy, {
      maxElemsToParse: maxReadableElements,
      serializer: (node) => node as HTMLElement,
    }).parse()
  } catch {
    // Readability throws when the page has more elements than `maxElemsToParse`.
    return { title, canonicalHref, readableMarkdown: null }
  }
  const content = article?.content
  if (content === null || content === undefined) {
    return { title, canonicalHref, readableMarkdown: null }
  }
  sanitizeContentUrls(content)
  const markdown = createMarkdownConverter().turndown(content).replaceAll('\0', '').trim()
  return {
    title,
    canonicalHref,
    readableMarkdown: markdown === '' ? null : markdown.slice(0, maxReadableMarkdownChars),
  }
}

/** Reads the page's title, trimmed, without NUL, and cut to the length the backend accepts. */
export function readPageTitle(doc: Document): string | null {
  return doc.title.replaceAll('\0', '').trim().slice(0, maxPageTitleChars) || null
}

/** Reads the page's canonical link, resolved against the document's base URL. */
export function findCanonicalHref(doc: Document): string | null {
  const href = doc.querySelector('link[rel~="canonical" i][href]')?.getAttribute('href')
  if (href === null || href === undefined) {
    return null
  }
  try {
    return new URL(href, doc.baseURI).href
  } catch {
    return null
  }
}

/**
 * Drops link targets and images whose address is not a plain web URL, and strips secrets from
 * the rest, so the Markdown carries no tokens or embedded `data:` payloads.
 */
function sanitizeContentUrls(content: Element) {
  const base = content.ownerDocument.baseURI
  for (const link of content.querySelectorAll('a[href]')) {
    const href = sanitizeCaptureUrl(link.getAttribute('href') ?? '', base)
    if (href === null) {
      link.removeAttribute('href')
    } else {
      link.setAttribute('href', href)
    }
  }
  for (const image of content.querySelectorAll('img')) {
    const src = sanitizeCaptureUrl(image.getAttribute('src') ?? '', base)
    if (src === null) {
      image.remove()
    } else {
      image.setAttribute('src', src)
      image.removeAttribute('srcset')
    }
  }
}

/** Markdown with `#` headings and fenced code blocks. */
function createMarkdownConverter(): TurndownService {
  return new TurndownService({
    headingStyle: 'atx',
    codeBlockStyle: 'fenced',
    bulletListMarker: '-',
  })
}
