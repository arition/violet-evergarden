import { describe, expect, it } from 'vitest'
import { mergeFirstPage } from '@/lib/libraryApi'
import { libraryItem } from '@/test/libraryApp'

const titles = (page: { items: { title: string | null }[] }) => page.items.map((item) => item.title)

describe('mergeFirstPage', () => {
  it('puts arrivals first and keeps older loaded pages with their cursor', () => {
    const [a, b, c, d] = ['A', 'B', 'C', 'D'].map((title) => libraryItem({ title }))
    const arrival = libraryItem({ title: 'New', capturedAt: '2030-01-01T00:00:00Z' })

    const merged = mergeFirstPage(
      { items: [a!, b!, c!, d!], nextCursor: 'after-d' },
      { items: [arrival, a!, b!], nextCursor: 'after-b' },
    )

    expect(titles(merged)).toEqual(['New', 'A', 'B', 'C', 'D'])
    expect(merged.nextCursor).toBe('after-d')
  })

  it('drops items that left the filter within the refreshed range', () => {
    const [a, b, c] = ['A', 'B', 'C'].map((title) => libraryItem({ title }))

    const merged = mergeFirstPage(
      { items: [a!, b!, c!], nextCursor: 'after-c' },
      { items: [a!, c!], nextCursor: 'after-c' },
    )

    expect(titles(merged)).toEqual(['A', 'C'])
    expect(merged.nextCursor).toBe('after-c')
  })

  it('uses the fresh page alone when it reaches the end of the library', () => {
    const [a, b] = ['A', 'B'].map((title) => libraryItem({ title }))

    expect(
      mergeFirstPage({ items: [a!, b!], nextCursor: null }, { items: [b!], nextCursor: null }),
    ).toEqual({
      items: [b],
      nextCursor: null,
    })
  })

  it('orders items captured in the same millisecond by their microseconds', () => {
    const later = libraryItem({ title: 'Later', capturedAt: '2026-05-01T10:00:00.1234569+00:00' })
    const earlier = libraryItem({
      title: 'Earlier',
      capturedAt: '2026-05-01T10:00:00.1234561+00:00',
    })

    const merged = mergeFirstPage(
      { items: [later, earlier], nextCursor: 'after-earlier' },
      { items: [later], nextCursor: 'after-later' },
    )

    expect(titles(merged)).toEqual(['Later', 'Earlier'])
  })
})
