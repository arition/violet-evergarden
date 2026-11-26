// @vitest-environment-options {"url": "https://news.example.com/story/1"}
import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest'
import { serializePageSnapshot } from './pageSnapshot'

/** Synthetic resources the page can read, by URL. Anything else fails like a CORS or network error. */
const resources = new Map<string, () => Response>()
const requests: Array<{ url: string; init: RequestInit }> = []

/** A tiny synthetic PNG signature followed by filler bytes. */
const pngBytes = new Uint8Array([0x89, 0x50, 0x4e, 0x47, 0x0d, 0x0a, 0x1a, 0x0a, 1, 2, 3, 4])

function serve(url: string, body: BodyInit, type: string) {
  resources.set(url, () => new Response(body, { headers: { 'Content-Type': type } }))
}

/** Marks an `<img>` as loaded, as the browser would once it has decoded the image. */
function markLoaded(image: HTMLImageElement) {
  Object.defineProperty(image, 'complete', { configurable: true, value: true })
  Object.defineProperty(image, 'naturalWidth', { configurable: true, value: 640 })
}

/** Parses an archive the way the snapshot viewer would read it. */
function parseArchive(html: string): Document {
  return new DOMParser().parseFromString(html, 'text/html')
}

/** Every address-like value in the archive that would make a viewer load something. */
function loadingReferences(archive: Document): string[] {
  const found: string[] = []
  for (const element of archive.querySelectorAll('*')) {
    for (const attribute of Array.from(element.attributes)) {
      const name = attribute.name.toLowerCase()
      const isFollowedLink =
        name === 'href' && (element.localName === 'a' || element.localName === 'link')
      if (
        (['src', 'href', 'xlink:href', 'poster', 'srcset', 'background'].includes(name) &&
          !isFollowedLink &&
          !attribute.value.startsWith('data:') &&
          !attribute.value.startsWith('#')) ||
        (name === 'style' && /url\((?!["']?(?:data:|#))/i.test(attribute.value))
      ) {
        found.push(`${element.localName}[${name}=${attribute.value}]`)
      }
    }
  }
  for (const style of archive.querySelectorAll('style')) {
    for (const match of style.textContent?.matchAll(/url\(\s*["']?([^"')]*)/gi) ?? []) {
      if (!match[1]!.startsWith('data:') && !match[1]!.startsWith('#')) {
        found.push(`style url(${match[1]})`)
      }
    }
    if (/@import/i.test(style.textContent ?? '')) {
      found.push('style @import')
    }
  }
  return found
}

beforeEach(() => {
  resources.clear()
  requests.length = 0
  vi.spyOn(globalThis, 'fetch').mockImplementation(async (input, init = {}) => {
    const url = input instanceof Request ? input.url : input.toString()
    requests.push({ url, init })
    const answer = resources.get(url)
    if (answer === undefined) {
      throw new TypeError('Failed to fetch')
    }
    return answer()
  })
  document.head.innerHTML = ''
  document.body.innerHTML = ''
  document.title = 'Synthetic story'
})

afterEach(() => {
  vi.restoreAllMocks()
})

describe('serializePageSnapshot', () => {
  it('archives the live page without scripts, typed values, frames or handlers', async () => {
    document.head.innerHTML = `
      <meta http-equiv="refresh" content="0;url=https://elsewhere.example/">
      <meta name="description" content="A synthetic story">
      <link rel="preload" href="/fonts/preload.woff2" as="font">
      <link rel="canonical" href="/story/1?utm_source=feed&amp;token=abc">
      <script>window.secret = 1</script>`
    document.body.innerHTML = `
      <h1 onclick="steal()">Story</h1>
      <a href="javascript:alert(1)">Bad link</a>
      <a href="/story/2?session=abc&amp;page=2">Next story</a>
      <form action="/comment" method="post">
        <input name="q" value="typed secret">
        <textarea>draft secret</textarea>
        <select><option selected>Card ending 4242</option></select>
        <button name="send" value="1" formaction="/send">Send</button>
      </form>
      <iframe src="https://ads.example/frame"></iframe>
      <div contenteditable="true">private draft</div>
      <noscript><img src="/tracker.gif"></noscript>
      <svg><use href="https://icons.example/sprite.svg#a"></use><use href="#local"></use><script>1</script></svg>
      <video src="/clip.mp4" poster="/poster.jpg"></video>`
    document.querySelector('input')!.value = 'typed after load'
    const late = document.createElement('p')
    late.textContent = 'Added after load'
    document.body.append(late)

    const html = await serializePageSnapshot(document, { signal: new AbortController().signal })

    expect(html).not.toBeNull()
    expect(html!.startsWith('<!DOCTYPE html>\n<html')).toBe(true)
    expect(html!.endsWith('</html>')).toBe(true)
    const archive = parseArchive(html!)
    expect(archive.querySelector('meta[charset]')?.getAttribute('charset')).toBe('utf-8')
    expect(archive.querySelector('h1')?.textContent).toBe('Story')
    expect(archive.body.textContent).toContain('Added after load')
    const removed = [
      'script',
      'iframe',
      'input',
      'textarea',
      'select',
      'video',
      'noscript',
      'meta[http-equiv]',
      'link[rel="preload"]',
      '[contenteditable]',
    ].filter((selector) => archive.querySelector(selector) !== null)
    expect(removed).toEqual([])
    for (const secret of [
      'typed secret',
      'typed after load',
      'draft secret',
      '4242',
      'private draft',
    ]) {
      expect(html).not.toContain(secret)
    }
    const handlers = Array.from(archive.querySelectorAll('*')).flatMap((element) =>
      Array.from(element.attributes).filter((attribute) => attribute.name.startsWith('on')),
    )
    expect(handlers).toEqual([])
    const links = Array.from(archive.querySelectorAll('a'), (link) => link.getAttribute('href'))
    expect(links).toEqual([null, 'https://news.example.com/story/2?page=2'])
    expect(archive.querySelector('link[rel="canonical"]')?.getAttribute('href')).toBe(
      'https://news.example.com/story/1?utm_source=feed',
    )
    expect(archive.querySelector('form')?.hasAttribute('action')).toBe(false)
    expect(archive.querySelector('button')?.attributes).toHaveLength(0)
    expect(Array.from(archive.querySelectorAll('use'), (use) => use.getAttribute('href'))).toEqual([
      null,
      '#local',
    ])
    expect(loadingReferences(archive)).toEqual([])
    // Nothing was fetched: the page had no images or stylesheets to inline.
    expect(requests).toEqual([])
  })

  it('inlines what the page can read and leaves out what it cannot', async () => {
    serve('https://news.example.com/media/hero.png', pngBytes, 'image/png')
    serve(
      'https://news.example.com/css/imported.css',
      '.badge { background: url(/img/badge.gif) }',
      'text/css',
    )
    serve('https://news.example.com/img/badge.gif', 'GIF89a', 'image/gif')
    serve('https://news.example.com/img/bg.png', pngBytes, 'image/png')
    serve('https://news.example.com/fonts/serif.woff2', 'wOF2', 'font/woff2')
    serve('https://news.example.com/img/inline.png', pngBytes, 'image/png')
    serve(
      'https://cdn.partner.example/theme.css',
      '.theme { background-image: url("pattern.png"); content: "</style><img src=https://leak.example/x>" }',
      'text/css',
    )
    serve('https://cdn.partner.example/pattern.png', pngBytes, 'image/png')
    serve('https://news.example.com/img/set.png', pngBytes, 'image/png')
    document.head.innerHTML = `
      <style>
        @import url("/css/imported.css");
        @font-face { font-family: Serif; src: url(/fonts/serif.woff2) format("woff2"); }
        body { background: url("/img/bg.png"); }
        .shape { fill: url(#gradient); }
      </style>
      <link rel="stylesheet" href="https://cdn.partner.example/theme.css" media="screen">
      <link rel="stylesheet" href="https://blocked.example/private.css">`
    document.body.innerHTML = `
      <img id="hero" src="/media/hero.png" srcset="/media/hero-2x.png 2x" alt="Hero">
      <img id="cross" src="https://cdn.hotlink.example/photo.jpg" alt="Protected">
      <img id="lazy" src="/media/later.png" alt="Not loaded yet">
      <div id="inline" style="background-image: url('/img/inline.png'); color: red"></div>
      <div id="set" style='background-image: image-set("/img/set.png" 1x, "/img/set.png" type("image/png") 2x)'></div>`
    markLoaded(document.querySelector('#hero')!)
    markLoaded(document.querySelector('#cross')!)

    const html = await serializePageSnapshot(document, { signal: new AbortController().signal })

    const archive = parseArchive(html!)
    expect(loadingReferences(archive)).toEqual([])
    const hero = archive.querySelector('#hero')!
    expect(hero.getAttribute('src')).toMatch(/^data:image\/png;base64,/)
    expect(hero.hasAttribute('srcset')).toBe(false)
    expect(archive.querySelector('#cross')?.hasAttribute('src')).toBe(false)
    expect(archive.querySelector('#cross')?.getAttribute('alt')).toBe('Protected')
    expect(archive.querySelector('#lazy')?.hasAttribute('src')).toBe(false)
    const inline = archive.querySelector('#inline')!.getAttribute('style')!
    expect(inline).toContain('url("data:image/png;base64,')
    expect(inline).toContain('color: red')
    expect(archive.querySelector('#set')!.getAttribute('style')).toContain('type("image/png")')
    const css = Array.from(archive.querySelectorAll('style'), (style) => style.textContent).join(
      '\n',
    )
    expect(css).toContain('.badge')
    expect(css).toContain('url("data:image/gif;base64,')
    expect(css).toContain('url("data:font/woff2;base64,')
    expect(css).toMatch(/url\("?#gradient"?\)/)
    expect(css).toContain('.theme')
    expect(archive.querySelector('style[media="screen"]')).not.toBeNull()
    expect(archive.querySelectorAll('link')).toHaveLength(0)

    // Same-origin reads go as the page; cross-origin reads use CORS without credentials.
    const heroRead = requests.find((request) => request.url.endsWith('/media/hero.png'))!
    expect(heroRead.init).toMatchObject({ mode: 'same-origin', credentials: 'same-origin' })
    const crossRead = requests.find((request) => request.url.includes('cdn.hotlink.example'))!
    expect(crossRead.init).toMatchObject({ mode: 'cors', credentials: 'omit' })
    expect(requests.some((request) => request.url.endsWith('/media/later.png'))).toBe(false)
    expect(requests.some((request) => request.url.endsWith('hero-2x.png'))).toBe(false)
  })

  it('leaves out resources that no longer fit and refuses pages over the limit', async () => {
    serve('https://news.example.com/media/big.png', new Uint8Array(6_000), 'image/png')
    document.body.innerHTML = '<p>Short story</p><img id="big" src="/media/big.png" alt="Big">'
    markLoaded(document.querySelector('#big')!)
    const signal = new AbortController().signal

    const fitted = await serializePageSnapshot(document, { signal, maxBytes: 7_000 })
    expect(parseArchive(fitted!).querySelector('#big')?.hasAttribute('src')).toBe(false)
    expect(new Blob([fitted!]).size).toBeLessThanOrEqual(7_000)

    const roomy = await serializePageSnapshot(document, { signal, maxBytes: 64_000 })
    expect(parseArchive(roomy!).querySelector('#big')?.getAttribute('src')).toMatch(/^data:/)

    document.body.innerHTML = `<p>${'Long story. '.repeat(1_000)}</p>`
    expect(await serializePageSnapshot(document, { signal, maxBytes: 7_000 })).toBeNull()
  })
})
