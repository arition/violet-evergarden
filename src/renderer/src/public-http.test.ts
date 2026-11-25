import assert from 'node:assert/strict'
import test from 'node:test'
import {
  createPublicLoad,
  DestinationRejected,
  parsePublicUrl,
  type PublicResponse,
} from './public-http.js'

/** Builds a small HTTP response without contacting an origin. */
function reply(url: URL, location?: string): PublicResponse {
  return {
    url,
    status: location ? 302 : 200,
    headers: location ? { location } : {},
    body: Buffer.alloc(0),
  }
}

test('rejects non-public URL syntax before resolution', () => {
  for (const url of [
    'file:///capture.html',
    'https://owner:secret@archive.test/',
    'https://localhost/',
    'https://preview.localhost/',
    'http://archive.test:3000/',
    'http://127.0.0.1/',
    'http://100.64.0.1/',
    'http://192.0.2.1/',
    'http://192.31.196.1/',
    'http://192.52.193.1/',
    'http://192.175.48.1/',
    'http://169.254.0.1/',
    'http://[::ffff:127.0.0.1]/',
    'http://[64:ff9b::127.0.0.1]/',
    'http://[fe80::1]/',
    'http://[2001:db8::1]/',
    'http://[2620:4f:8000::1]/',
  ]) {
    assert.throws(() => parsePublicUrl(url), DestinationRejected, url)
  }
  assert.equal(
    parsePublicUrl('https://archive.test/page#fragment').href,
    'https://archive.test/page',
  )
})

test('rejects mixed DNS answers without attempting a connection', async () => {
  const load = createPublicLoad(
    async () => ['93.184.216.34', '127.0.0.1'],
    async () => assert.fail('Private address reached the dialer'),
  )
  await assert.rejects(
    load(parsePublicUrl('https://archive.test/'), true, new AbortController().signal),
    DestinationRejected,
  )
})

test('pins the approved address and performs new DNS validation on redirects', async () => {
  let lookups = 0
  const endpoints: string[] = []
  const load = createPublicLoad(
    async () => (++lookups === 1 ? ['93.184.216.34'] : ['10.0.0.1']),
    async (url, address) => {
      endpoints.push(address)
      return reply(url, '/next')
    },
  )
  await assert.rejects(
    load(parsePublicUrl('http://archive.test/start'), true, new AbortController().signal),
    DestinationRejected,
  )
  assert.deepEqual(endpoints, ['93.184.216.34'])
  assert.equal(lookups, 2)
})

test('never delivers a cross-origin redirect as a same-origin browser resource', async () => {
  const destinations: string[] = []
  const load = createPublicLoad(
    async () => ['93.184.216.34'],
    async (url) => {
      destinations.push(url.origin)
      return reply(url, 'https://other.test/asset.png')
    },
  )
  await assert.rejects(
    load(parsePublicUrl('https://archive.test/asset.png'), false, new AbortController().signal),
  )
  assert.deepEqual(destinations, ['https://archive.test'])
})
