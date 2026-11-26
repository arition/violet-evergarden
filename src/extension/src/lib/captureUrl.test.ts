import { describe, expect, it } from 'vitest'
import { sanitizeCaptureUrl, selectCanonicalPageUrl } from './captureUrl'

describe('sanitizeCaptureUrl', () => {
  it.each([
    ['https://example.com/a?b=1#section', 'https://example.com/a?b=1'],
    ['https://user:pass@example.com/a', 'https://example.com/a'],
    ['https://example.com/a?access_token=x&page=2', 'https://example.com/a?page=2'],
    ['https://example.com/cb?code=x&state=y&lang=en', 'https://example.com/cb?lang=en'],
    [
      'https://bucket.s3.amazonaws.com/cat.png?X-Amz-Signature=x&X-Amz-Credential=y&X-Amz-Expires=60',
      'https://bucket.s3.amazonaws.com/cat.png',
    ],
    [
      'https://cdn.example.com/a.jpg?Expires=1&Signature=x&Key-Pair-Id=k',
      'https://cdn.example.com/a.jpg',
    ],
    ['https://example.com/a?api_key=x&apiKey=y&sessionid=z&PHPSESSID=w', 'https://example.com/a'],
    ['https://example.com/a?auth=x&auth_code=y&author=bob', 'https://example.com/a?author=bob'],
    ['https://example.com/shop;jsessionid=ABC123/item', 'https://example.com/shop/item'],
    ['https://example.com/a?q=cats&utm_source=x', 'https://example.com/a?q=cats&utm_source=x'],
  ])('cleans %s', (input, expected) => {
    expect(sanitizeCaptureUrl(input)).toBe(expected)
  })

  it('resolves relative addresses against a base', () => {
    expect(sanitizeCaptureUrl('/img/cat.png?token=x', 'https://example.com/page')).toBe(
      'https://example.com/img/cat.png',
    )
  })

  it.each([
    'data:image/png;base64,AAAA',
    'blob:https://example.com/1',
    'javascript:alert(1)',
    'not a url',
  ])('refuses %s', (input) => {
    expect(sanitizeCaptureUrl(input)).toBeNull()
  })

  it('refuses addresses longer than the backend accepts', () => {
    expect(sanitizeCaptureUrl(`https://example.com/${'a'.repeat(4096)}`)).toBeNull()
  })
})

describe('selectCanonicalPageUrl', () => {
  it('uses a same-origin canonical link and ignores one on another origin', () => {
    expect(selectCanonicalPageUrl('https://news.example.com/a?ref=feed', '/a?token=x')).toBe(
      'https://news.example.com/a',
    )
    expect(
      selectCanonicalPageUrl('https://news.example.com/a', 'https://elsewhere.example.net/a'),
    ).toBe('https://news.example.com/a')
    expect(selectCanonicalPageUrl('https://news.example.com/a#top', null)).toBe(
      'https://news.example.com/a',
    )
  })
})
