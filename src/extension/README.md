# Extension

The WXT browser extension for Chrome, Edge and Firefox. From the repository root, install with `pnpm install --frozen-lockfile`, then from `src/extension`:

```sh
pnpm build          # Chrome MV3 into .output/chrome-mv3
pnpm build:edge     # Edge MV3 into .output/edge-mv3
pnpm build:firefox  # Firefox MV2 into .output/firefox-mv2
pnpm typecheck      # vue-tsc
pnpm lint           # oxlint
pnpm format:check   # oxfmt
pnpm test           # Vitest unit and component tests
```

The tests use WXT's in-memory browser APIs, `fake-indexeddb`, and a stubbed `fetch` that plays the backend's pairing and capture routes with synthetic fixtures. They never reach a network.

This version pairs with the server, stores the Device Token and keeps an offline outbox. It does not capture pages or images yet; later capture code hands its payloads to the outbox.

## Permissions

The manifest asks for `storage` and `alarms` only. Settings asks for access to the single HTTPS origin the owner enters, from the click on **Pair with server** or **Verify and save token**, through the optional `https://*/*` grant (`optional_host_permissions` in MV3, `optional_permissions` in Firefox MV2). Chromium grants that host and port. Firefox match patterns cannot include a port, so Firefox grants every port on that host; the background still sends requests only to the exact stored origin. Disconnecting, or connecting to a different server, gives the old origin's access back.

Settings opens in a tab, because Firefox closes a popup when a permission prompt appears.

## Pairing

The owner enters the address they use to open Violet, such as `https://violet.example.net`. Plain HTTP, user names, paths, queries and fragments are refused, as the backend accepts device requests only over HTTPS at `OwnerAuth__Origin`. The default device name comes from the target browser, not the user agent.

The background calls `POST /api/auth/devices/pair-request` and opens `/pair#code=<approvalCode>` in a new tab, where the owner signs in and approves. The approval code is also shown in settings with a **Copy** button for pasting. The requester proof stays in `browser.storage.session`, which is kept in memory, and is never put in a URL or shown on a page. While settings is open the background checks `pair-exchange` every five seconds, and an alarm keeps checking every 30 seconds after it closes. It waits longer when the server sends `Retry-After`. A pending request lasts five minutes, the backend's limit, and is lost when the browser restarts.

A token created in Violet's settings can be pasted instead, with a **Show** / **Hide** button to verify it before submitting. The background checks it with an empty `POST /api/ingest/preflight` before saving it.

The Device Token is saved in `browser.storage.local` (10 MB quota in Chromium, or Firefox's IndexedDB origin quota without `unlimitedStorage`). Only the background reads it; settings and the popup get redacted status through runtime messages, and the background answers only messages from the extension's own pages. By default, browsers expose `storage.local` to every extension context, including content scripts (`storage.session` is restricted to trusted extension contexts by default and holds up to 10 MB in memory). At startup the background calls `storage.local.setAccessLevel({ accessLevel: 'TRUSTED_CONTEXTS' })` where supported (Chrome and Edge 140+); Firefox does not implement `setAccessLevel` (Bugzilla 1724754), so future content scripts in Firefox can still reach `storage.local` if compromised and must run minimal, isolated code without reading `storage.local`. This build registers no content scripts.

Device requests omit cookies and the referrer, skip the HTTP cache and are not redirected: the background treats a redirect as a failure. The extension sends no telemetry.

## Offline outbox

Captures are written to IndexedDB (`violet-outbox`) before any upload. The background sends them oldest first to `/api/ingest/webpage` or `/api/ingest/image` with `Authorization: Bearer ve_pat_...`. Sending starts when a capture is queued, when the background starts, when the owner presses **Send now**, and when the retry alarm fires. Only one drain runs at a time.

| Limit                    | Value   |
| ------------------------ | ------- |
| Captures                 | 500     |
| Serialized capture size  | 64 MiB  |
| Total serialized storage | 256 MiB |

A full outbox refuses new captures and keeps the ones already queued. The 64 MiB limit matches the backend's capture body limit.

| Server answer                                 | What the outbox does                                                         |
| --------------------------------------------- | ---------------------------------------------------------------------------- |
| `2xx`                                         | Deletes the capture and continues.                                           |
| `400`, `409`, `413`, `415`                    | Keeps the capture out of sending and continues. The owner can discard it.    |
| `401`                                         | Deletes the token and stops. Settings asks the owner to pair again.          |
| No connection, redirect, `408`, `429`, `5xx`  | Stops and retries after 30 seconds, doubling up to 30 minutes, with jitter.  |
| Other `4xx`, including `403` and `404`        | Stops and retries on the same schedule. Settings asks the owner to check it. |
| Browser access to the server origin withdrawn | Stops without retrying until the owner allows access again in settings.      |

`Retry-After` lengthens the wait when the server asks for more time. Settings shows reasons and counts but never captured content or server error text.

Each capture is bound to the server origin and pairing that were current when it was queued. After a revocation, a disconnect or a switch to another server, those captures are held: they are never sent automatically. Settings lists them by origin. Captures for the server the extension is connected to now can be sent with the current connection; captures for any other origin can only be discarded.

If the browser stops the background during an upload that the server completed, the capture is sent again on the next attempt. The backend deduplicates webpages by canonical URL and images by content and source.
