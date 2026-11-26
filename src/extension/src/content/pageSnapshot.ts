import { encodeBase64 } from '@/lib/base64'
import { sanitizeCaptureUrl } from '@/lib/captureUrl'
import { maxHtmlSnapshotBytes } from '@/lib/vaultCapture'
import { readPageResource } from './imageReader'

/**
 * Live-DOM single-file HTML serializer for explicit `Vault` saves.
 *
 * It copies the page as the owner sees it into an inert document, where nothing loads or runs,
 * strips everything that could run code, hold typed values or load something from the network,
 * and inlines images, stylesheets and fonts as `data:` URLs. Resources are read only the way the
 * page itself could read them (see `readPageResource`); anything else is left out of the archive.
 */

/** Pages with more elements than this are refused rather than archived. */
export const maxSnapshotElements = 100_000
/** Largest single image, stylesheet or font inlined into a snapshot. */
const maxResourceBytes = 8 * 1024 * 1024
/** Time allowed for one resource read. */
const resourceTimeoutMs = 10_000
/** Time allowed for all resource reads together; later ones are left out. */
const resourceDeadlineMs = 45_000
/** Most resource reads per snapshot, counting repeats once. */
const maxResourceReads = 600
/** Resource reads running at the same time. */
const resourceConcurrency = 6
/** How deep nested `@import` rules are followed. */
const maxImportDepth = 3
/** Room kept free for the doctype and `<meta charset>`. */
const reservedBytes = 4 * 1024

/**
 * Elements dropped with their content: scripts, embedded frames and plugins, media players,
 * form fields that can hold what the owner typed, and elements that change how the archive
 * loads (`base`, `meta` refresh and CSP are handled separately).
 */
const removedSelector = [
  'script',
  'noscript',
  'template',
  'iframe',
  'frame',
  'frameset',
  'object',
  'embed',
  'applet',
  'portal',
  'fencedframe',
  'input',
  'textarea',
  'select',
  'option',
  'optgroup',
  'datalist',
  'output',
  'canvas',
  'video',
  'audio',
  'source',
  'track',
  'param',
  'base',
  'meta[http-equiv]',
  'meta[charset]',
  '[contenteditable]:not([contenteditable="false" i])',
].join(',')

/** Attributes that load, submit or point somewhere on their own, removed from every element. */
const removedAttributes = new Set([
  'srcset',
  'imagesrcset',
  'sizes',
  'srcdoc',
  'poster',
  'background',
  'lowsrc',
  'dynsrc',
  'data',
  'codebase',
  'classid',
  'archive',
  'action',
  'formaction',
  'formmethod',
  'formtarget',
  'ping',
  'manifest',
  'longdesc',
  'profile',
  'cite',
  'integrity',
  'nonce',
  'crossorigin',
  'referrerpolicy',
  'autofocus',
  'autoplay',
])

/** SVG elements whose `href` loads an image, which is inlined like an `<img>`. */
const svgImageElements = new Set(['image', 'feimage'])

/** Options for one snapshot. */
export interface PageSnapshotOptions {
  /** Stops resource reads, for example when the extension unloads. */
  signal: AbortSignal
  /** Largest UTF-8 size of the finished document. */
  maxBytes?: number
}

/** A resource the inert copy refers to, waiting to be inlined. */
type ResourceJob =
  | { kind: 'image'; element: Element; attribute: string; src: string }
  | { kind: 'stylesheet'; element: Element; css: string | null; href: string | null; base: string }
  | { kind: 'style-attribute'; element: Element; css: string }

/**
 * Serializes the document into a single-file HTML archive, or returns null when the page has
 * more than `maxSnapshotElements` elements or the result would exceed `maxBytes`. Resources
 * that cannot be read, or that no longer fit, are left out; the page still archives.
 */
export async function serializePageSnapshot(
  doc: Document,
  options: PageSnapshotOptions,
): Promise<string | null> {
  const maxBytes = options.maxBytes ?? maxHtmlSnapshotBytes
  if (doc.documentElement === null || doc.getElementsByTagName('*').length > maxSnapshotElements) {
    return null
  }
  const documentUrl = doc.URL
  const live = doc.documentElement
  // An inert document has no browsing context, so nothing in the copy loads or runs.
  const inert = doc.implementation.createHTMLDocument('')
  const root = inert.importNode(live, true) as HTMLElement
  inert.replaceChild(root, inert.documentElement)

  // Read what only the live page knows before the copy changes shape: which image each `<img>`
  // shows and the rules each stylesheet holds. Both lists are in the same document order.
  const jobs: ResourceJob[] = []
  collectImages(live, root, jobs)
  collectStylesheets(live, root, documentUrl, jobs)
  collectAdoptedStylesheets(doc, root, documentUrl, jobs)

  for (const element of root.querySelectorAll(removedSelector)) {
    element.remove()
  }
  removeLinks(root)
  cleanAttributes(root, documentUrl, jobs)
  addCharset(root)

  const baseBytes = utf8Length(`<!DOCTYPE html>\n${root.outerHTML}`) + reservedBytes
  if (baseBytes > maxBytes) {
    return null
  }
  const inliner = new ResourceInliner(documentUrl, maxBytes - baseBytes, options.signal)
  // Jobs inside removed elements, such as an image in an editable region, are skipped.
  await inliner.apply(jobs.filter((job) => root.contains(job.element)))

  const html = `<!DOCTYPE html>\n${root.outerHTML}`.replaceAll('\0', '')
  return utf8Length(html) <= maxBytes ? html : null
}

/** Records the image each `<img>` shows, for images the page has finished loading. */
function collectImages(live: Element, root: Element, jobs: ResourceJob[]) {
  const liveImages = live.querySelectorAll('img')
  const copies = root.querySelectorAll('img')
  liveImages.forEach((image, index) => {
    const copy = copies[index]
    if (copy === undefined) {
      return
    }
    copy.removeAttribute('src')
    const src = image.currentSrc || image.src
    if (src !== '' && image.complete && image.naturalWidth > 0) {
      jobs.push({ kind: 'image', element: copy, attribute: 'src', src })
    }
  })
}

/**
 * Records the CSS of every `<style>` and stylesheet `<link>`. Rules come from the CSSOM when
 * the page can read them, which includes rules added by script; a cross-origin sheet the page
 * cannot read is fetched later under the page's CORS rules instead.
 */
function collectStylesheets(
  live: Element,
  root: Element,
  documentUrl: string,
  jobs: ResourceJob[],
) {
  const liveSheets = live.querySelectorAll('style, link')
  const copies = root.querySelectorAll('style, link')
  liveSheets.forEach((element, index) => {
    const copy = copies[index]
    if (copy === undefined) {
      return
    }
    // Compared by name rather than `instanceof`, which differs across Firefox's Xray wrappers.
    if (element.localName === 'style') {
      const style = element as HTMLStyleElement
      const css = readRules(style.sheet) ?? style.textContent ?? ''
      jobs.push({ kind: 'stylesheet', element: copy, css, href: null, base: documentUrl })
    } else if (element.localName === 'link' && isStylesheetLink(element)) {
      const link = element as HTMLLinkElement
      if (!link.disabled && link.href !== '') {
        jobs.push({
          kind: 'stylesheet',
          element: copy,
          css: readRules(link.sheet),
          href: link.href,
          base: link.href,
        })
      }
    }
  })
}

/** Adds constructed stylesheets, which have no element, as `<style>` at the end of `<head>`. */
function collectAdoptedStylesheets(
  doc: Document,
  root: Element,
  documentUrl: string,
  jobs: ResourceJob[],
) {
  const head = root.querySelector('head')
  for (const sheet of doc.adoptedStyleSheets ?? []) {
    const css = readRules(sheet)
    if (css === null || head === null) {
      continue
    }
    const style = root.ownerDocument.createElement('style')
    head.append(style)
    jobs.push({ kind: 'stylesheet', element: style, css, href: null, base: documentUrl })
  }
}

/** The text of a sheet's rules, or null when the page may not read them (or there is no sheet). */
function readRules(sheet: CSSStyleSheet | null): string | null {
  if (sheet === null) {
    return null
  }
  try {
    return Array.from(sheet.cssRules, (rule) => rule.cssText).join('\n')
  } catch {
    // Cross-origin sheets without CORS throw a SecurityError.
    return null
  }
}

/**
 * Removes every `<link>` except stylesheets, which become `<style>` once inlined, and the
 * canonical link, which only names an address. Preloads, icons and manifests would load.
 */
function removeLinks(root: Element) {
  for (const link of root.querySelectorAll('link')) {
    const rel = link.getAttribute('rel')?.toLowerCase().split(/\s+/) ?? []
    if (!rel.includes('stylesheet') && !rel.includes('canonical')) {
      link.remove()
    }
  }
  // SVG animations can rewrite a link or image address after the page loads.
  for (const animation of root.querySelectorAll('set, animate')) {
    if (/href|src/i.test(animation.getAttribute('attributeName') ?? '')) {
      animation.remove()
    }
  }
}

/**
 * Walks every element of the copy and removes event handlers and attributes that load or point
 * somewhere. Links keep cleaned web addresses, in-page `#` references stay, SVG images are
 * queued for inlining and inline `style` attributes with `url()` are queued for rewriting.
 */
function cleanAttributes(root: Element, documentUrl: string, jobs: ResourceJob[]) {
  for (const element of [root, ...root.querySelectorAll('*')]) {
    const name = element.localName
    // A copy, since removing attributes changes the live list being walked.
    for (const attribute of Array.from(element.attributes)) {
      const attributeName = attribute.name.toLowerCase()
      const value = attribute.value
      if (attributeName.startsWith('on') || removedAttributes.has(attributeName)) {
        element.removeAttribute(attribute.name)
      } else if (attributeName === 'href' || attributeName === 'xlink:href') {
        cleanHref(element, attribute.name, value, documentUrl, jobs)
      } else if (attributeName === 'src') {
        element.removeAttribute(attribute.name)
      } else if (attributeName === 'style' && /url\(|image-set\(/i.test(value)) {
        jobs.push({ kind: 'style-attribute', element, css: value })
      }
    }
    if (name === 'button') {
      element.removeAttribute('name')
      element.removeAttribute('value')
    } else if (name === 'form') {
      element.removeAttribute('method')
      element.removeAttribute('target')
    }
  }
}

/** Keeps a link's cleaned web address, an in-page reference, or queues an SVG image. */
function cleanHref(
  element: Element,
  attributeName: string,
  value: string,
  documentUrl: string,
  jobs: ResourceJob[],
) {
  const name = element.localName.toLowerCase()
  const trimmed = value.trim()
  if (trimmed.startsWith('#')) {
    return
  }
  if (svgImageElements.has(name)) {
    element.removeAttribute(attributeName)
    jobs.push({ kind: 'image', element, attribute: attributeName, src: trimmed })
    return
  }
  // Only links the owner can follow, and the canonical link, keep a cleaned address; neither
  // loads by itself. Stylesheet links are inlined from the address read before cleaning, and
  // other references to outside documents, such as SVG `<use>`, are dropped.
  if (name === 'a' || name === 'area' || (name === 'link' && !isStylesheetLink(element))) {
    const href = sanitizeCaptureUrl(trimmed, documentUrl)
    if (href === null) {
      element.removeAttribute(attributeName)
    } else {
      element.setAttribute(attributeName, href)
    }
    return
  }
  element.removeAttribute(attributeName)
}

function isStylesheetLink(element: Element): boolean {
  return (element.getAttribute('rel') ?? '').toLowerCase().split(/\s+/).includes('stylesheet')
}

/** Puts `<meta charset="utf-8">` first in `<head>`, since the archive is stored as UTF-8. */
function addCharset(root: Element) {
  const doc = root.ownerDocument
  let head = root.querySelector('head')
  if (head === null) {
    head = doc.createElement('head')
    root.prepend(head)
  }
  const meta = doc.createElement('meta')
  meta.setAttribute('charset', 'utf-8')
  head.prepend(meta)
}

/**
 * Reads resources and rewrites the copy to use them as `data:` URLs, within a byte budget, a
 * read count and a deadline. Each address is read once; every use of it counts against the
 * budget, since each use repeats the data in the document.
 */
class ResourceInliner {
  private readonly documentUrl: string
  private remainingBytes: number
  private readonly signal: AbortSignal
  private readonly reads = new Map<string, Promise<string | null>>()
  private readonly queue: Array<() => void> = []
  private running = 0

  constructor(documentUrl: string, budgetBytes: number, signal: AbortSignal) {
    this.documentUrl = documentUrl
    this.remainingBytes = budgetBytes
    this.signal = AbortSignal.any([signal, AbortSignal.timeout(resourceDeadlineMs)])
  }

  /** Inlines every job, images and stylesheets alike, in document order. */
  async apply(jobs: ResourceJob[]) {
    await Promise.all(jobs.map((job) => this.applyJob(job)))
  }

  private async applyJob(job: ResourceJob) {
    switch (job.kind) {
      case 'image': {
        const dataUrl = this.claim(await this.read(job.src, this.documentUrl, 'image'))
        if (dataUrl !== null) {
          job.element.setAttribute(job.attribute, dataUrl)
        }
        return
      }
      case 'style-attribute':
        job.element.setAttribute('style', await this.inlineCss(job.css, this.documentUrl, 0))
        return
      case 'stylesheet': {
        let css = job.css
        if (css === null && job.href !== null) {
          css = await this.readText(job.href, this.documentUrl)
        }
        // The stylesheet's own text counts here; the data inlined into it counts as it is read.
        if (css === null || this.claimText(css) === null) {
          job.element.remove()
          return
        }
        const inlined = await this.inlineCss(css, job.base, 0)
        const style = job.element.ownerDocument.createElement('style')
        const media = job.element.getAttribute('media')
        if (media !== null) {
          style.setAttribute('media', media)
        }
        style.textContent = inlined
        job.element.replaceWith(style)
        return
      }
    }
  }

  /**
   * Rewrites a stylesheet so it loads nothing: `@import` rules are replaced by the imported
   * CSS (to `maxImportDepth` levels), and every `url()` and `image-set()` address becomes a
   * `data:` URL, or an empty `data:,` when it cannot be read. `@namespace` URLs are names, not
   * loads, and stay as they are, as do `url(#id)` references inside the page.
   */
  private async inlineCss(css: string, base: string, depth: number): Promise<string> {
    const namespaces: string[] = []
    let text = css.replace(/@namespace[^;]*;/gi, (rule) => {
      namespaces.push(rule)
      return `@namespace ${namespaces.length - 1};`
    })
    text = await replaceAsync(text, importPattern, async (_match, ...groups: string[]) => {
      const href = groups[1] ?? groups[3] ?? ''
      const media = (groups[4] ?? '').trim()
      const imported =
        depth < maxImportDepth
          ? await this.readText(resolveCssUrl(href, base), this.documentUrl)
          : null
      if (imported === null) {
        return ''
      }
      const inner = await this.inlineCss(imported, resolveCssUrl(href, base), depth + 1)
      return media === '' ? inner : `@media ${media} {\n${inner}\n}`
    })
    text = rewriteImageSetStrings(text)
    text = await replaceAsync(text, urlPattern, async (match, ...groups: string[]) => {
      const raw = unescapeCss(groups[0] ?? groups[1] ?? groups[2] ?? '').trim()
      if (raw.startsWith('#') || raw.startsWith('data:')) {
        return match
      }
      if (raw === '') {
        return 'url("data:,")'
      }
      const dataUrl = this.claim(await this.read(resolveCssUrl(raw, base), this.documentUrl, 'any'))
      return `url("${dataUrl ?? 'data:,'}")`
    })
    return (
      text
        .replace(/@namespace (\d+);/g, (_match, index: string) => namespaces[Number(index)] ?? '')
        // `<style>` holds raw text in HTML; escaping `</` keeps CSS strings from closing it early.
        .replaceAll('</', '<\\/')
        .replaceAll('\0', '')
    )
  }

  /** Reads a stylesheet as text. Only CSS or unlabeled text responses are accepted. */
  private async readText(href: string, documentUrl: string): Promise<string | null> {
    const resource = await this.fetch(href, documentUrl)
    if (
      resource === null ||
      !(resource.contentType === '' || resource.contentType === 'text/css')
    ) {
      return null
    }
    try {
      return await resource.blob.text()
    } catch {
      return null
    }
  }

  /** Reads one address as a `data:` URL, once per address, or null when it cannot be used. */
  private read(src: string, documentUrl: string, accept: 'image' | 'any'): Promise<string | null> {
    const key = `${accept} ${src}`
    let pending = this.reads.get(key)
    if (pending === undefined) {
      if (this.reads.size >= maxResourceReads) {
        return Promise.resolve(null)
      }
      pending = this.fetch(src, documentUrl).then(async (resource) => {
        const mime = resource === null ? null : pickDataMime(resource.contentType, accept)
        if (resource === null || mime === null) {
          return null
        }
        try {
          return `data:${mime};base64,${encodeBase64(new Uint8Array(await resource.blob.arrayBuffer()))}`
        } catch {
          return null
        }
      })
      this.reads.set(key, pending)
    }
    return pending
  }

  /** Runs a page-access read with limited concurrency. */
  private async fetch(src: string, documentUrl: string) {
    if (this.signal.aborted) {
      return null
    }
    await this.slot()
    try {
      return await readPageResource(src, documentUrl, {
        maxBytes: maxResourceBytes,
        timeoutMs: resourceTimeoutMs,
        signal: this.signal,
      })
    } finally {
      this.release()
    }
  }

  private slot(): Promise<void> {
    if (this.running < resourceConcurrency) {
      this.running += 1
      return Promise.resolve()
    }
    return new Promise((resolve) => this.queue.push(resolve))
  }

  private release() {
    const next = this.queue.shift()
    if (next === undefined) {
      this.running -= 1
    } else {
      next()
    }
  }

  /** Spends budget on one use of a `data:` URL, or returns null when it no longer fits. */
  private claim(dataUrl: string | null): string | null {
    if (dataUrl === null || dataUrl.length > this.remainingBytes) {
      return null
    }
    this.remainingBytes -= dataUrl.length
    return dataUrl
  }

  /** Spends budget on stylesheet text, measured in UTF-8 bytes. */
  private claimText(css: string): string | null {
    const bytes = utf8Length(css)
    if (bytes > this.remainingBytes) {
      return null
    }
    this.remainingBytes -= bytes
    return css
  }
}

/** `@import url("a.css") screen;` or `@import "a.css";`, with optional media after the address. */
const importPattern = /@import\s+(?:url\(\s*(["']?)(.*?)\1\s*\)|(["'])(.*?)\3)([^;]*);/gi
/** `url(...)` with a double-quoted, single-quoted or bare address. */
const urlPattern = /url\(\s*(?:"((?:[^"\\]|\\.)*)"|'((?:[^'\\]|\\.)*)'|([^)"'\s]*))\s*\)/gi

/**
 * `image-set()` may name images as plain strings, which load like `url()`. Each such string is
 * wrapped in `url()` so the next step inlines it; strings inside `type()` are MIME types and
 * stay.
 */
function rewriteImageSetStrings(css: string): string {
  let result = ''
  let index = 0
  const opener = /(?:-webkit-)?image-set\(/gi
  for (let match = opener.exec(css); match !== null; match = opener.exec(css)) {
    const start = match.index + match[0].length
    let depth = 1
    let end = start
    for (; end < css.length && depth > 0; end += 1) {
      const character = css[end]
      if (character === '(') {
        depth += 1
      } else if (character === ')') {
        depth -= 1
      } else if (character === '"' || character === "'") {
        const close = css.indexOf(character, end + 1)
        end = close === -1 ? css.length : close
      }
    }
    const inner = css.slice(start, end - 1)
    const rewritten = inner.replace(
      /(type\(\s*)?(["'])((?:(?!\2)[^\\]|\\.)*)\2/g,
      (token, typePrefix: string | undefined, quote: string, value: string) =>
        typePrefix === undefined ? `url(${quote}${value}${quote})` : token,
    )
    result += css.slice(index, start) + rewritten + ')'
    index = end
    opener.lastIndex = end
  }
  return result + css.slice(index)
}

/** Picks the MIME type of a `data:` URL, refusing documents and scripts. */
function pickDataMime(contentType: string, accept: 'image' | 'any'): string | null {
  const type = /^[a-z0-9.+-]+\/[a-z0-9.+-]+$/.test(contentType) ? contentType : ''
  if (type.startsWith('image/')) {
    return type
  }
  if (type === '' || type === 'application/octet-stream' || type === 'binary/octet-stream') {
    return 'application/octet-stream'
  }
  if (accept === 'image' || /html|javascript|ecmascript|xml|json/.test(type)) {
    return null
  }
  return type
}

/** Resolves a CSS address against the stylesheet's own address. */
function resolveCssUrl(value: string, base: string): string {
  try {
    return new URL(value, base).href
  } catch {
    return value
  }
}

/** Undoes CSS backslash escapes in an address, such as `\(` or `\31 `. */
function unescapeCss(value: string): string {
  return value.replace(
    /\\(?:([0-9a-f]{1,6})\s?|(.))/gi,
    (_match, hex: string | undefined, other: string | undefined) => {
      if (hex === undefined) {
        return other ?? ''
      }
      const codePoint = Number.parseInt(hex, 16)
      return codePoint > 0 && codePoint <= 0x10ffff ? String.fromCodePoint(codePoint) : '\ufffd'
    },
  )
}

/** Replaces every match of a global pattern with the result of an async callback. */
async function replaceAsync(
  text: string,
  pattern: RegExp,
  replace: (match: string, ...groups: string[]) => Promise<string>,
): Promise<string> {
  const matches = [...text.matchAll(pattern)]
  const replacements = await Promise.all(
    matches.map((match) => replace(match[0], ...match.slice(1).map((group) => group))),
  )
  let result = ''
  let index = 0
  matches.forEach((match, position) => {
    result += text.slice(index, match.index) + replacements[position]
    index = match.index + match[0].length
  })
  return result + text.slice(index)
}

/** UTF-8 size of a string without allocating its bytes twice. */
function utf8Length(text: string): number {
  return new Blob([text]).size
}
