import MarkdownIt from 'markdown-it'
import type { Token } from 'markdown-it'
import { h } from 'vue'
import type { VNode, VNodeArrayChildren } from 'vue'
import { toExternalHref } from '@/lib/externalLink'

/**
 * CommonMark plus tables and strikethrough. Raw HTML stays text, bare URLs are not turned into
 * links, and quotes are left as captured.
 */
const parser = new MarkdownIt('default', { html: false, linkify: false, typographer: false })

const linkClass =
  'font-medium text-primary underline underline-offset-4 hover:text-primary/80 focus-visible:rounded-sm focus-visible:ring-2 focus-visible:ring-ring focus-visible:outline-none'

/**
 * Turns captured Markdown into Vue nodes for the Reader view.
 *
 * Captured pages are untrusted, so nothing goes through `innerHTML`. Each Markdown token maps to
 * a fixed element from a short list, and the only attributes copied are a checked `http(s)` link
 * target, a numeric list start, and table cell alignment. Images never load: they become a text
 * label, linked to the original image when its URL is `http(s)`, so reading makes no request to
 * another site. Markdown headings move one level down because the item title is the page's `h1`.
 */
export function renderReaderMarkdown(markdown: string): VNodeArrayChildren {
  return buildTree(parser.parse(markdown, {}), renderBlock, renderBlockLeaf)
}

/** Builds an element from an opening token and the nodes collected before its closing token. */
type ContainerRenderer = (open: Token, children: VNodeArrayChildren) => VNodeArrayChildren

/** Renders a token that neither opens nor closes an element. */
type LeafRenderer = (token: Token) => VNodeArrayChildren

/**
 * Nests markdown-it's flat token stream by matching each opening token with its closing one.
 * An unmatched closing token is dropped and an unclosed element is closed at the end, so
 * malformed input cannot unbalance the output.
 */
function buildTree(
  tokens: Token[],
  renderContainer: ContainerRenderer,
  renderLeaf: LeafRenderer,
): VNodeArrayChildren {
  const root: VNodeArrayChildren = []
  const stack: { open: Token; children: VNodeArrayChildren }[] = []
  const current = () => stack.at(-1)?.children ?? root
  const close = () => {
    const frame = stack.pop()!
    current().push(...renderContainer(frame.open, frame.children))
  }
  for (const token of tokens) {
    if (token.nesting === 1) {
      stack.push({ open: token, children: [] })
    } else if (token.nesting === -1) {
      if (stack.length > 0) close()
    } else {
      current().push(...renderLeaf(token))
    }
  }
  while (stack.length > 0) close()
  return root
}

/** Renders a block element. Unknown block types keep their content without a wrapper. */
function renderBlock(open: Token, children: VNodeArrayChildren): VNodeArrayChildren {
  switch (open.type) {
    case 'paragraph_open':
      // Tight list items hide their paragraph wrapper.
      return open.hidden ? children : [h('p', children)]
    case 'heading_open': {
      const level = Math.min(Number(open.tag.slice(1)) + 1, 6)
      return [h(`h${level}`, { class: headingClass(level) }, children)]
    }
    case 'bullet_list_open':
      return [h('ul', { class: 'flex list-disc flex-col gap-1 pl-6' }, children)]
    case 'ordered_list_open': {
      const start = Number(open.attrGet('start') ?? 1)
      return [
        h(
          'ol',
          {
            class: 'flex list-decimal flex-col gap-1 pl-6',
            start: Number.isSafeInteger(start) && start !== 1 ? start : undefined,
          },
          children,
        ),
      ]
    }
    case 'list_item_open':
      return [h('li', { class: 'pl-1' }, children)]
    case 'blockquote_open':
      return [
        h(
          'blockquote',
          { class: 'flex flex-col gap-3 border-l-2 pl-4 text-muted-foreground' },
          children,
        ),
      ]
    case 'table_open':
      return [
        h('div', { class: 'overflow-x-auto' }, [
          h('table', { class: 'w-full border-collapse text-sm' }, children),
        ]),
      ]
    case 'thead_open':
      return [h('thead', children)]
    case 'tbody_open':
      return [h('tbody', children)]
    case 'tr_open':
      return [h('tr', { class: 'border-b' }, children)]
    case 'th_open':
    case 'td_open': {
      const isHeader = open.type === 'th_open'
      return [
        h(
          isHeader ? 'th' : 'td',
          {
            scope: isHeader ? 'col' : undefined,
            class: ['px-3 py-2', isHeader && 'font-semibold', alignClass(open)],
          },
          children,
        ),
      ]
    }
    default:
      return children
  }
}

/** Renders a block token without children of its own, such as code, a rule, or inline content. */
function renderBlockLeaf(token: Token): VNodeArrayChildren {
  switch (token.type) {
    case 'inline':
      return buildTree(token.children ?? [], renderInline, renderInlineLeaf)
    case 'fence':
    case 'code_block':
      return [
        h('pre', { class: 'overflow-x-auto rounded-lg bg-muted p-3 font-mono text-sm leading-6' }, [
          h('code', token.content),
        ]),
      ]
    case 'hr':
      return [h('hr', { class: 'border-border' })]
    default:
      // Raw HTML blocks are off, but any leftover block is shown as text.
      return token.content === '' ? [] : [h('p', token.content)]
  }
}

/** Renders inline formatting. Links keep their text but only become links for `http(s)` targets. */
function renderInline(open: Token, children: VNodeArrayChildren): VNodeArrayChildren {
  switch (open.type) {
    case 'strong_open':
      return [h('strong', { class: 'font-semibold' }, children)]
    case 'em_open':
      return [h('em', children)]
    case 's_open':
      return [h('s', children)]
    case 'link_open': {
      const href = toExternalHref(stringAttr(open, 'href'))
      return href === null ? children : [externalLink(href, children)]
    }
    default:
      return children
  }
}

/** Renders inline text, code, line breaks and images. Images become text, never `<img>`. */
function renderInlineLeaf(token: Token): VNodeArrayChildren {
  switch (token.type) {
    case 'text':
      return [token.content]
    case 'code_inline':
      return [
        h('code', { class: 'rounded bg-muted px-1 py-0.5 font-mono text-[0.9em]' }, token.content),
      ]
    case 'softbreak':
      return ['\n']
    case 'hardbreak':
      return [h('br')]
    case 'image': {
      const label = token.content.trim() === '' ? 'Image' : `Image: ${token.content.trim()}`
      const href = toExternalHref(stringAttr(token, 'src'))
      const text = h('span', { class: 'italic' }, `[${label}]`)
      return [href === null ? text : externalLink(href, [text])]
    }
    default:
      // Inline HTML is off, so anything else is shown as its source text.
      return token.content === '' ? [] : [token.content]
  }
}

/** A link to a captured page or image that opens in a new tab without sending a referrer. */
function externalLink(href: string, children: VNodeArrayChildren): VNode {
  return h(
    'a',
    {
      href,
      target: '_blank',
      rel: 'noopener noreferrer',
      referrerpolicy: 'no-referrer',
      class: linkClass,
    },
    [...children, h('span', { class: 'sr-only' }, ' (opens in a new tab)')],
  )
}

/** Reads an attribute as a string, or `null` when it is missing. */
function stringAttr(token: Token, name: string): string | null {
  const value = token.attrGet(name)
  return value === null ? null : String(value)
}

/** Table cell alignment classes, written out in full so Tailwind finds them. */
const alignClasses: Record<string, string> = {
  'text-align:left': 'text-left',
  'text-align:center': 'text-center',
  'text-align:right': 'text-right',
}

/** Maps markdown-it's `text-align` style on a table cell to a fixed class, ignoring any other style. */
function alignClass(cell: Token): string {
  return alignClasses[stringAttr(cell, 'style') ?? ''] ?? 'text-left'
}

/** Sizes reader headings below the page title. */
function headingClass(level: number): string {
  if (level === 2) return 'text-xl font-semibold tracking-tight text-balance'
  if (level === 3) return 'text-lg font-semibold text-balance'
  return 'text-base font-semibold'
}
