import { describe, expect, it } from 'vitest'
import { toExternalHref } from '@/lib/externalLink'

describe('toExternalHref', () => {
  it('keeps absolute http and https URLs', () => {
    expect(toExternalHref('https://example.test/a?b=c')).toBe('https://example.test/a?b=c')
    expect(toExternalHref('http://example.test/')).toBe('http://example.test/')
  })

  it('rejects other schemes, relative URLs and embedded credentials', () => {
    for (const url of [
      'javascript:alert(1)',
      'data:text/html,hi',
      '/api/items',
      'https://user:secret@example.test/',
      null,
    ]) {
      expect(toExternalHref(url)).toBeNull()
    }
  })
})
