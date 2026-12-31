# Optional URL renderer

The renderer is a private HTTP service for the backend. It starts a fresh, sandboxed Chromium process for each capture. The browser runs offline; its HTTP routes receive only responses that the sidecar's public-only client fetches over a checked, pinned address. Redirects are rechecked. The browser cannot send owner cookies, authorization headers, or referrers. Service workers, WebSockets, downloads, and extra frame navigation are blocked. Blocked or unavailable subresources are omitted.

## Local development

Use Node.js 24 LTS. From the repository root:

```sh
pnpm install --frozen-lockfile
pnpm --filter renderer exec playwright install chromium
pnpm --filter renderer build
pnpm --filter renderer start
```

The renderer listens on `127.0.0.1:3000` by default. Set `Renderer__BaseUrl=http://127.0.0.1:3000` on the Development backend. To verify with a controlled Chromium fixture, run `pnpm --filter renderer test:browser`. The regular `pnpm --filter renderer test` suite verifies URL and address checks without installing Chromium.

## Deployment boundary

The Compose overlay sets the backend's `Renderer__BaseUrl` to `http://renderer:3000`, does not publish a renderer port, and caps memory, CPU, and processes. `deploy/renderer.Dockerfile` builds an image with the matching headless Chromium running as the unprivileged `renderer` user. The overlay keeps only the `SYS_CHROOT` capability required by the [Chromium sandbox](https://playwright.dev/docs/docker#crawling-and-scraping) alongside a read-only root filesystem. The kernel and container seccomp profile must allow user namespaces; the renderer does not fall back to `--no-sandbox`. To check the sandbox in a running container, run `node --test dist/snapshot-server.smoke.js` inside it; the test serves fixtures through the sidecar's own transport and makes no outside requests. Keep it off service networks it does not need and do not mount owner data or credentials. An egress firewall should cover sensitive destinations routed over public address ranges.

The sidecar accepts one capture at a time and loads up to six subresources at once. Other supported requests wait for a free slot. Each capture has a 15-second deadline and allows up to 64 outbound fetch steps including redirects. The HTML document can be up to 1 MiB and each subresource up to 2 MiB, with a 12 MiB limit on all origin response bodies combined. A PNG screenshot is capped at 16 million pixels and 8 MiB. Failed or oversized captures are not published. The private response contains an effective URL, rendered HTML, and an optional Base64 PNG; the backend still processes the HTML as untrusted and stores it without serving it.
