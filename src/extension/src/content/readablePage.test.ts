// @vitest-environment-options {"url": "https://blog.example.com/posts/7"}
import { beforeEach, describe, expect, it } from 'vitest'
import { maxReadableElements } from '@/lib/passiveObservation'
import { extractReadablePage } from './readablePage'

const paragraph =
  'A synthetic paragraph about tide pools and the creatures living in them. '.repeat(10)

beforeEach(() => {
  document.head.innerHTML = '<link rel="canonical" href="https://blog.example.com/posts/7">'
  document.title = '  Tide pools  '
  document.body.innerHTML = `
    <article>
      <h1>Tide pools</h1>
      <p>${paragraph}</p>
      <p>${paragraph}</p>
      <p><a href="https://shop.example.com/?ref=blog&amp;sessionid=abc">Shop</a>
        <img src="data:image/png;base64,AAAA" alt="inline">
        <img src="/media/crab.jpg?X-Amz-Signature=sig" alt="Crab"></p>
      <p><input type="password" value="pw-in-a-field"> <select><option selected>Card ending 4242</option></select></p>
    </article>`
})

describe('extractReadablePage', () => {
  it('converts the article to Markdown without form values or URL secrets', () => {
    const page = extractReadablePage(document)

    expect(page.title).toBe('Tide pools')
    expect(page.canonicalHref).toBe('https://blog.example.com/posts/7')
    expect(page.readableMarkdown).toContain('creatures living in them')
    expect(page.readableMarkdown).toContain('(https://shop.example.com/?ref=blog)')
    expect(page.readableMarkdown).toContain('![Crab](https://blog.example.com/media/crab.jpg)')
    expect(page.readableMarkdown).not.toMatch(/sessionid|X-Amz|data:image|pw-in-a-field|4242/)
  })

  it('leaves the live page untouched', () => {
    const before = document.body.innerHTML

    extractReadablePage(document)

    expect(document.body.innerHTML).toBe(before)
    expect(document.querySelector('input')).not.toBeNull()
  })

  it('keeps the title but skips extraction on very large pages', () => {
    const filler = document.createElement('div')
    filler.append(
      ...Array.from({ length: maxReadableElements }, () => document.createElement('span')),
    )
    document.body.append(filler)

    expect(extractReadablePage(document)).toEqual({
      title: 'Tide pools',
      canonicalHref: 'https://blog.example.com/posts/7',
      readableMarkdown: null,
    })
  })
})
