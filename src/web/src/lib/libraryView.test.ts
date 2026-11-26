import { describe, expect, it } from 'vitest'
import { defaultLibraryView, readLibraryView, toLibraryQuery } from '@/lib/libraryView'

const collection = '11111111-1111-4111-8111-111111111111'
const tag = '22222222-2222-4222-8222-222222222222'

describe('library view query', () => {
  it('round-trips a view through the address bar and leaves defaults out', () => {
    const view = {
      tier: 'Stream',
      media: 'Images',
      layout: 'editorial',
      collectionId: collection,
      tagId: null,
    } as const

    expect(toLibraryQuery(view)).toEqual({
      tier: 'Stream',
      media: 'Images',
      layout: 'editorial',
      collection,
    })
    expect(readLibraryView(toLibraryQuery(view) as Record<string, string>)).toEqual(view)
    expect(toLibraryQuery(defaultLibraryView)).toEqual({})
  })

  it('falls back to defaults for unknown, repeated or malformed values', () => {
    expect(
      readLibraryView({
        tier: 'Archive',
        media: ['Images', 'Webpages'],
        layout: 'grid',
        tag: 'lichen',
      }),
    ).toEqual(defaultLibraryView)
  })

  it('prefers a collection when both a collection and a tag are present', () => {
    expect(readLibraryView({ collection, tag })).toMatchObject({
      collectionId: collection,
      tagId: null,
    })
  })
})
