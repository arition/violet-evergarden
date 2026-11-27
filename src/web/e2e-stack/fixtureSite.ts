import { randomBytes } from 'node:crypto'
import { createServer } from 'node:http'
import type { Server } from 'node:http'
import type { AddressInfo } from 'node:net'
import { syntheticPhoto } from './rasters.ts'

/** One page of the fixture site, with the large image it shows near the top. */
export interface FixturePage {
  path: string
  title: string
  /** Path of the image the page shows at 480x480 CSS pixels. */
  imagePath: string
}

/** Cookie each page sets, which its images then require. */
const visitCookie = 'fixture_visit'

/**
 * A small website for passive capture, served on loopback. The browser reaches it under public
 * looking host names that `--host-resolver-rules` maps to 127.0.0.1, because the extension never
 * observes `localhost` or private addresses. Every host serves the same pages and images.
 *
 * Images are hotlink protected: they load only with the cookie the page set and a `Referer` from
 * the same host, as on sites that refuse direct downloads. A server-side fetch gets a 403.
 */
export class FixtureSite {
  /** Each image's bytes by path, so tests can compare digests with what was captured. */
  readonly images = new Map<string, Buffer>()
  private readonly pages = new Map<string, FixturePage>()
  private server: Server | undefined

  /**
   * Adds an article page and its image, drawn with `syntheticPhoto(480, 480, hue, seed)`. Images
   * with the same path share bytes.
   */
  addPage(page: FixturePage, hue: number, seed = 0) {
    this.pages.set(page.path, page)
    if (!this.images.has(page.imagePath)) {
      this.images.set(page.imagePath, syntheticPhoto(480, 480, hue, seed))
    }
  }

  /** Starts listening on an ephemeral loopback port and returns it. */
  async start(): Promise<number> {
    this.server = createServer((request, response) => {
      const path = new URL(request.url ?? '/', 'http://fixture').pathname
      const image = this.images.get(path)
      if (image !== undefined) {
        if (
          !isFromVisitedPage(request.headers.cookie, request.headers.referer, request.headers.host)
        ) {
          response.writeHead(403).end()
          return
        }
        response.writeHead(200, { 'Content-Type': 'image/png', 'Content-Length': image.length })
        response.end(image)
        return
      }
      const page = this.pages.get(path)
      if (page === undefined) {
        response.writeHead(404).end()
        return
      }
      response.writeHead(200, {
        'Content-Type': 'text/html; charset=utf-8',
        'Set-Cookie': `${visitCookie}=${randomBytes(8).toString('hex')}; Path=/; HttpOnly; SameSite=Lax`,
      })
      response.end(articleHtml(page))
    })
    await new Promise<void>((resolve) => this.server!.listen(0, '127.0.0.1', resolve))
    return (this.server.address() as AddressInfo).port
  }

  /** Stops the loopback HTTP server. */
  async stop() {
    await new Promise((resolve) => this.server?.close(resolve))
  }
}

/** Whether an image request carries the visit cookie and a `Referer` from the same host. */
function isFromVisitedPage(
  cookie: string | undefined,
  referer: string | undefined,
  host: string | undefined,
): boolean {
  const hasVisit = (cookie ?? '')
    .split(';')
    .some((part) => part.trim().startsWith(`${visitCookie}=`))
  let refererHost: string | null = null
  try {
    refererHost = referer === undefined ? null : new URL(referer).host
  } catch {
    refererHost = null
  }
  return hasVisit && refererHost !== null && refererHost === host
}

/** A plain article long enough for Readability to treat as the main content. */
function articleHtml(page: FixturePage): string {
  const paragraph =
    'The keeper climbed the spiral stair at dusk, trimmed the wick, and wrote the weather in the log. ' +
    'Ships passed the headland in the fog, and the lamp turned until morning over the cold water.'
  return `<!doctype html>
<html lang="en">
<head>
  <meta charset="utf-8">
  <title>${page.title}</title>
  <link rel="canonical" href="${page.path}">
  <style>body { font: 18px/1.6 Georgia, serif; max-width: 42rem; margin: 2rem auto; } img { display: block; }</style>
</head>
<body>
  <article>
    <h1>${page.title}</h1>
    <img src="${page.imagePath}" width="480" height="480" alt="The lamp room at dusk">
    ${Array.from({ length: 6 }, (_, index) => `<p>${index + 1}. ${paragraph}</p>`).join('\n    ')}
  </article>
</body>
</html>`
}
