import { describe, expect, it } from 'vitest'
import { readSnapshotLink } from '@/lib/snapshotLink'

const itemId = '0f8fad5b-d9cb-469f-a165-70867728950e'
const sig = '0123456789abcdef'.repeat(4)
const path = `/api/snapshots/${itemId}/raw`

describe('readSnapshotLink', () => {
  it('accepts the signed route for the expected item on this origin', () => {
    expect(readSnapshotLink(`${path}?exp=1772366700&sig=${sig}`, itemId)).toEqual({
      src: `${path}?exp=1772366700&sig=${sig}`,
      expiresAt: 1772366700_000,
    })
    // An absolute URL on this origin is reduced to its path and query.
    expect(
      readSnapshotLink(`${window.location.origin}${path}?exp=1772366700&sig=${sig}`, itemId)?.src,
    ).toBe(`${path}?exp=1772366700&sig=${sig}`)
    // Uppercase IDs in the address bar still match the server's lowercase route.
    expect(readSnapshotLink(`${path}?exp=1&sig=${sig}`, itemId.toUpperCase())).not.toBeNull()
  })

  it.each([
    [
      'another item',
      `/api/snapshots/${'1'.repeat(8)}-d9cb-469f-a165-70867728950e/raw?exp=1&sig=${sig}`,
    ],
    ['another origin', `https://elsewhere.test${path}?exp=1&sig=${sig}`],
    ['a protocol-relative URL', `//elsewhere.test${path}?exp=1&sig=${sig}`],
    ['another route', `/api/media/${itemId}/raw?exp=1&sig=${sig}`],
    ['a path with an extra segment', `${path}/x?exp=1&sig=${sig}`],
    ['an encoded path', `/api/snapshots/${itemId}%2Fraw?exp=1&sig=${sig}`],
    ['a fragment', `${path}?exp=1&sig=${sig}#top`],
    [
      'credentials',
      `${window.location.protocol}//user:pass@${window.location.host}${path}?exp=1&sig=${sig}`,
    ],
    ['a missing signature', `${path}?exp=1`],
    ['an extra parameter', `${path}?exp=1&sig=${sig}&next=/`],
    ['a repeated parameter', `${path}?exp=1&exp=2&sig=${sig}`],
    ['an uppercase signature', `${path}?exp=1&sig=${sig.toUpperCase()}`],
    ['a short signature', `${path}?exp=1&sig=${sig.slice(2)}`],
    ['a non-numeric expiry', `${path}?exp=soon&sig=${sig}`],
    ['a zero-padded expiry', `${path}?exp=01&sig=${sig}`],
    ['a javascript URL', `javascript:alert(1)//${path}?exp=1&sig=${sig}`],
    ['a data URL', `data:text/html,<p>${path}?exp=1&sig=${sig}</p>`],
  ])('rejects %s', (_case, url) => {
    expect(readSnapshotLink(url, itemId)).toBeNull()
  })

  it('rejects anything that is not a string or an item that is not a UUID', () => {
    expect(readSnapshotLink(undefined, itemId)).toBeNull()
    expect(readSnapshotLink({ url: path }, itemId)).toBeNull()
    expect(readSnapshotLink(`${path}?exp=1&sig=${sig}`, '../media')).toBeNull()
  })
})
