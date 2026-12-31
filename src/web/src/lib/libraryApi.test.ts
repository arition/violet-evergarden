import { describe, expect, it } from 'vitest'
import { refreshLibraryPages } from '@/lib/libraryApi'
import { libraryItem } from '@/test/libraryApp'

describe('refreshLibraryPages', () => {
  it('keeps the loaded range and its cursor when arrivals fill more than one page', async () => {
    const arrivals = ['New', 'Also new', 'Between pages'].map((title) => libraryItem({ title }))
    const shown = [libraryItem({ title: 'A' }), libraryItem({ title: 'B' })]
    const older = libraryItem({ title: 'Not loaded yet' })
    const refreshed = await refreshLibraryPages(
      { items: shown, nextCursor: 'after-b' },
      async (cursor) => {
        if (cursor === null) return { items: arrivals.slice(0, 2), nextCursor: 'after-two' }
        if (cursor === 'after-two') {
          return { items: [arrivals[2]!, shown[0]!], nextCursor: 'after-a' }
        }
        return { items: [shown[1]!, older], nextCursor: null }
      },
    )

    expect(refreshed).toEqual({ items: [...arrivals, ...shown], nextCursor: 'after-b' })
  })

  it('drops an item that left the filter on a later page even when the first page is unchanged', async () => {
    const [a, b, c, d, e] = ['A', 'B', 'C', 'D', 'E'].map((title) => libraryItem({ title }))
    const refreshed = await refreshLibraryPages(
      { items: [a!, b!, c!, d!], nextCursor: 'after-d' },
      async (cursor) =>
        cursor === null
          ? { items: [a!, b!], nextCursor: 'after-b' }
          : { items: [c!, e!], nextCursor: 'after-e' },
    )

    expect(refreshed).toEqual({ items: [a, b, c, e], nextCursor: 'after-e' })
  })

  it('uses the fresh page alone when it reaches the end of the library', async () => {
    const [a, b] = ['A', 'B'].map((title) => libraryItem({ title }))

    const refreshed = await refreshLibraryPages(
      { items: [a!, b!], nextCursor: null },
      async () => ({ items: [b!], nextCursor: null }),
    )
    expect(refreshed).toEqual({ items: [b], nextCursor: null })
  })

  it('orders items captured in the same millisecond by their microseconds', async () => {
    const later = libraryItem({ title: 'Later', capturedAt: '2026-05-01T10:00:00.1234569+00:00' })
    const earlier = libraryItem({
      title: 'Earlier',
      capturedAt: '2026-05-01T10:00:00.1234561+00:00',
    })

    const refreshed = await refreshLibraryPages(
      { items: [later, earlier], nextCursor: 'after-earlier' },
      async (cursor) =>
        cursor === null
          ? { items: [later], nextCursor: 'after-later' }
          : { items: [earlier], nextCursor: 'after-earlier' },
    )

    expect(refreshed).toEqual({ items: [later, earlier], nextCursor: 'after-earlier' })
  })
})
