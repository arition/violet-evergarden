import assert from 'node:assert/strict'
import { once } from 'node:events'
import { createServer, type Server } from 'node:http'
import type { AddressInfo } from 'node:net'
import test from 'node:test'
import { type RenderedSnapshot } from './playwright-capture.js'
import { createPublicLoad } from './public-http.js'
import { createSnapshotServer } from './snapshot-server.js'

/** Listens on a unique loopback port for the lifetime of one smoke test. */
async function listen(server: Server): Promise<string> {
  server.listen(0, '127.0.0.1')
  await once(server, 'listening')
  return `http://127.0.0.1:${(server.address() as AddressInfo).port}`
}

/** Boots real Chromium through the sidecar while serving fixture bytes through its validated transport. */
test(
  'renders dynamic HTML and a full-page PNG without reaching a local listener',
  { timeout: 25_000 },
  async (t) => {
    let localRequests = 0
    const trap = createServer((_, response) => {
      localRequests++
      response.end()
    })
    trap.on('upgrade', (_, socket) => {
      localRequests++
      socket.destroy()
    })
    t.after(() => {
      trap.close()
    })
    const internal = await listen(trap)
    const hits: string[] = []
    const publicOrigin = 'https://publication.test'
    // Deferred scripts download together but append their chapters in document order before load.
    const chapters = Array.from({ length: 12 }, (_, index) => `Chapter ${index + 1}.`)
    const chapterPaths = chapters.map((_, index) => `/chapter-${index + 1}.js`)
    const fixtures: Record<string, [string, string]> = {
      '/story/': [
        'text/html; charset=utf-8',
        `<!doctype html><title>Browser fixture</title>
      <body style="min-height: 1700px"><main id="story">Initial</main>
      <script src="../story.js"></script><section id="chapters"></section>
      ${chapterPaths.map((path) => `<script defer src="${path}"></script>`).join('')}
      <img src="${internal}/blocked">
      <img src="https://private.example.test/rejected"></body>`,
      ],
      '/story.js': [
        'application/javascript',
        `document.querySelector('#story').textContent = 'Dynamically rendered';
      fetch('/excerpt').then(r => r.text()).then(text => document.querySelector('#story').append(' ' + text));
      document.body.dataset.cookie = document.cookie || 'none';
      new WebSocket('${internal.replace('http:', 'ws:')}/blocked');`,
      ],
      '/excerpt': ['text/plain', 'from fixture'],
    }
    for (const [index, path] of chapterPaths.entries()) {
      fixtures[path] = [
        'application/javascript',
        `document.querySelector('#chapters').append('${chapters[index]} ');`,
      ]
    }
    const server = createSnapshotServer(() =>
      createPublicLoad(
        async (host) => (host === 'private.example.test' ? ['127.0.0.1'] : ['93.184.216.34']),
        async (url, address, _, charge) => {
          assert.equal(address, '93.184.216.34')
          assert.equal(url.origin, publicOrigin)
          hits.push(url.pathname)
          if (url.pathname === '/redirect') {
            return { url, status: 302, headers: { location: '/story/' }, body: Buffer.alloc(0) }
          }
          const [type, text] = fixtures[url.pathname]
          const body = Buffer.from(text)
          charge(body.byteLength)
          return {
            url,
            status: 200,
            headers: { 'content-type': type, 'set-cookie': ['origin_secret=1'] },
            body,
          }
        },
      ),
    )
    t.after(() => {
      server.close()
    })
    const endpoint = (await listen(server)) + '/snapshot'
    const response = await fetch(endpoint, {
      method: 'POST',
      headers: { 'content-type': 'application/json' },
      body: JSON.stringify({ url: publicOrigin + '/redirect', visual: true }),
    })
    assert.equal(response.status, 200, response.status === 200 ? undefined : await response.text())
    const result = (await response.json()) as RenderedSnapshot
    assert.equal(result.effectiveUrl, publicOrigin + '/story/')
    assert.match(result.html, /Dynamically rendered from fixture/)
    assert.ok(result.html.includes(chapters.join(' ')), 'The snapshot includes every chapter')
    assert.match(result.html, /data-cookie="none"/)
    const png = Buffer.from(result.visualSnapshot ?? '', 'base64')
    assert.deepEqual(png.subarray(0, 8), Buffer.from([137, 80, 78, 71, 13, 10, 26, 10]))
    assert.ok(
      png.readUInt32BE(20) >= 1700,
      'Screenshot exceeds the viewport and includes the full page',
    )
    assert.deepEqual(
      hits.sort(),
      ['/excerpt', '/redirect', '/story.js', '/story/', ...chapterPaths].sort(),
    )
    assert.equal(localRequests, 0)
  },
)
