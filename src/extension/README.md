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

The tests use WXT's in-memory browser APIs, `fake-indexeddb`, and a stubbed `fetch` that plays the backend's pairing, preflight and capture routes and serves synthetic page images. The passive observer tests run the real observer in a jsdom page against the real background service, with fake timers and a stand-in `IntersectionObserver`. They never reach a network.

This version pairs with the server, stores the Device Token, keeps an offline outbox, and runs Mode 1 passive capture: readable pages after 10 seconds of active reading and large images that stay in view, both filtered by the privacy settings below. Explicit `Vault` saves come later.

## Permissions

The manifest asks for `storage`, `alarms` and `scripting`. `scripting` lets the background inject the passive observer into a tab; Chromium shows no install warning for it. The manifest lists no content scripts and no host permissions, so nothing runs in web pages after install.

Host access is optional, through the `http://*/*` and `https://*/*` patterns (`optional_host_permissions` in MV3, `optional_permissions` in Firefox MV2). Settings asks for it from a click, in two separate ways:

- **Server access.** From the click on **Pair with server** or **Verify and save token**, settings asks for the single HTTPS origin the owner enters. Chromium grants that host and port. Firefox match patterns cannot include a port, so Firefox grants every port on that host. Disconnecting, or connecting to a different server, gives the old origin's access back.
- **Website access.** **Allow access to websites** under Passive capture asks for every `http:` and `https:` site, which passive capture needs to read pages and images. **Remove website access** gives it back, and the browser's own extension settings can take it away too. Without it nothing is captured passively, whatever the pause switch says, and the popup says so.

Whatever is granted, the Device Token and captures go only to the exact stored server origin.

Settings opens in a tab, because Firefox closes a popup when a permission prompt appears.

## Pairing

The owner enters the address they use to open Violet, such as `https://violet.example.net`. Plain HTTP, user names, paths, queries and fragments are refused, as the backend accepts device requests only over HTTPS at `OwnerAuth__Origin`. The default device name comes from the target browser, not the user agent.

The background calls `POST /api/auth/devices/pair-request` and opens `/pair#code=<approvalCode>` in a new tab, where the owner signs in and approves. The approval code is also shown in settings with a **Copy** button for pasting. The requester proof stays in `browser.storage.session`, which is kept in memory, and is never put in a URL or shown on a page. While settings is open the background checks `pair-exchange` every five seconds, and an alarm keeps checking every 30 seconds after it closes. It waits longer when the server sends `Retry-After`. A pending request lasts five minutes, the backend's limit, and is lost when the browser restarts.

A token created in Violet's settings can be pasted instead, with a **Show** / **Hide** button to verify it before submitting. The background checks it with an empty `POST /api/ingest/preflight` before saving it.

The Device Token is saved in `browser.storage.local` (10 MB quota in Chromium, or Firefox's IndexedDB origin quota without `unlimitedStorage`). Only the background reads it; settings and the popup get redacted status through runtime messages, and the background answers only messages from the extension's own pages. By default, browsers expose `storage.local` to every extension context, including content scripts (`storage.session` is restricted to trusted extension contexts by default and holds up to 10 MB in memory). At startup the background calls `storage.local.setAccessLevel({ accessLevel: 'TRUSTED_CONTEXTS' })` where supported (Chrome and Edge 140+); Firefox does not implement `setAccessLevel` (Bugzilla 1724754), so a compromised content script in Firefox could still reach `storage.local`. The passive observer therefore never reads extension storage, holds no token, and talks to the background only through runtime messages.

Device requests omit cookies and the referrer, skip the HTTP cache and are not redirected: the background treats a redirect as a failure. The extension sends no telemetry.

## Passive capture privacy

Mode 1 passive capture is on by default once the browser is paired, and off before that. Settings has a **Pause passive capture everywhere** switch and a list of per-domain rules. The popup shows whether passive capture is on, paused, or waiting for website access.

Before passive capture looks at a tab, the background runs these checks in order. The first one that applies decides:

1. The browser is not paired: off.
2. The tab is in a private or incognito window: off. The background reads `incognito` from the browser's own `tabs.Tab` record, never from a page, and a tab without an explicit `incognito: false` counts as private.
3. The tab has no URL, or a URL other than `http:` or `https:`: off.
4. The owner paused capture: off.
5. A built-in exclusion matches: off. Owner rules cannot turn these off.
6. A `Block Domain` rule matches the host or any parent domain: off.
7. The most specific matching rule: `Pages Only` allows readable pages without viewport images, and `Always Stream` allows both. With no rule, pages and images are both allowed.

| Built-in exclusion | What it matches                                                                                                                                                                                                                                                                                                                         |
| ------------------ | --------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| Local network      | `localhost`, single-label names such as `nas`, names under `.localhost`, `.local`, `.lan`, `.home.arpa`, `.internal` and `.localdomain`, IPv4 0/8, 127/8, 10/8, 172.16/12, 192.168/16, 169.254/16 and 100.64/10 (Tailscale), IPv6 `::`, `::1`, fc00::/7, fe80::/10 and fec0::/10, and IPv6 forms that embed one of those IPv4 addresses |
| Violet server      | The paired server's host, on any port                                                                                                                                                                                                                                                                                                   |
| Sign-in            | A user name or password in the URL, hosts starting with labels such as `login.`, `accounts.` or `secure.`, identity providers such as Okta and Auth0, and path segments such as `/login`, `/sign_in`, `/oauth2` or `/wp-login.php`                                                                                                      |
| Webmail            | Hosts starting with `mail.`, `webmail.` or `outlook.`, providers such as Fastmail, Proton and iCloud, and path segments `/mail`, `/webmail`, `/owa` and `/roundcube`                                                                                                                                                                    |
| Banking            | Any host label containing `bank`, a short list of banks and payment services such as PayPal and Chase, and path segments containing `banking`                                                                                                                                                                                           |

The sign-in, webmail and banking checks are heuristics that catch common addresses; the pause switch and `Block Domain` rules cover other sites. Path segments are compared after percent-decoding (up to three rounds), lowercasing, and dropping `;` parameters and file extensions; hash routes such as `#/login` count too. Query strings are not checked.

Rules are matched on the host as the browser's URL parser writes it: lowercase, international names in punycode (`xn--`), IPv4 shorthand such as `0x7f.1` rewritten as `127.0.0.1`, and trailing dots removed. A rule for `example.com` covers `example.com` and its subdomains, but not `badexample.com` or `example.com.attacker.test`. A rule for an IP address matches only that address. When a domain is added, a leading `*.`, any scheme, port and path are dropped, `www.` is kept as typed, and single-label names such as `com` are refused. There is one rule per domain and at most 500 rules.

The settings live in `browser.storage.local` under `violet:passiveCapture`, and only the background reads or writes them. They hold the pause switch and the rules, with no record of visited pages, and checking a tab makes no network request. If the stored record is malformed, passive capture is paused and only the valid rules are kept; if storage cannot be read, the tab is skipped. These settings apply to passive `Stream` capture only. Explicit `Vault` saves follow their own rules.

The background runs these checks before it injects the passive observer, again on every observer request (route changes, returning to the page, and each capture), and once more right before a capture enters the outbox. Changing the pause switch or a rule, disconnecting, or removing website access also re-checks every observed tab straight away.

## Passive observation

The background injects the observer (`content-scripts/passive.js`) into a tab's top frame only when all of these hold: the tab has finished loading, it is the active tab of the focused window, the browser grants website access, and the privacy checks above allow the tab's own `tabs.Tab` record. Private, sensitive and blocked pages never run the observer. Browser pages that refuse scripts, such as extension stores, are not observed. If anything cannot be read, the tab is skipped.

The observer then asks the background for a session. The background accepts a request only from this extension's content script in the tab's top frame, with a URL equal to the tab's current URL and on the origin of the sending document. In Chromium the session is also bound to the sending document's `documentId`. A session is replaced when the observer starts again, and requests from an older one are refused.

| What                | Rule                                                                                                                                                                                            |
| ------------------- | ----------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| Page dwell          | 10 seconds of active time on one route. Time counts while the page is visible and its window has focus; switching away pauses the count.                                                        |
| Route changes       | `popstate`, `hashchange`, the Navigation API's `currententrychange` where supported, and a URL comparison once a second. A new route starts the count over and asks the background again.       |
| Leaving early       | Closing the tab, loading another page or reaching a blocked route before 10 seconds drops the pending capture.                                                                                  |
| Readable content    | Mozilla Readability on a copy of the page, converted to Markdown with Turndown, at most 1,048,576 characters. Pages with more than 30,000 elements are saved with their title only.             |
| Excluded from pages | Form controls (`input`, `textarea`, `select`, `button` and similar), editable regions, scripts and embedded frames. Link and image addresses are cleaned as described below.                    |
| Viewport images     | `<img>` elements in the top frame whose file and on-screen box are both at least 300×300 pixels, at least half in view for 1.5 seconds without a break while the page is active.                |
| Image limits        | 32 images per route, 1,000 watched elements per page, one read at a time, 16 MiB and 15 seconds per image. JPEG, PNG, WebP and GIF only; the background checks the bytes and computes the hash. |
| Pages Only domains  | Pages are captured; images are not watched.                                                                                                                                                     |

Images are read the way the page itself could read them. Same-origin images are fetched as the page, with its cookies and referrer, from the browser cache when possible, and may not redirect to another origin. Cross-origin images are fetched in CORS mode without credentials, so only servers that allow other sites to read them succeed. Images on hotlink-protected CDNs that send no CORS header, and images inside iframes, are not captured: the extension does not bypass CORS, change the referrer or forward cookies. CSS backgrounds, `srcset` candidates other than the one shown, and anything outside the viewport are never fetched.

Before an address is queued, the user name, password and fragment are removed, along with query parameters and `;jsessionid=` style path parameters that look like secrets: names containing `token`, `secret`, `password`, `session`, `signature`, `api_key` or `credential`, `X-Amz-*` and `X-Goog-*`, and `code`, `state`, `key`, `sig`, `sid`, `auth`, `otp`, `nonce`, `ticket`, `expires`, `policy` and `Key-Pair-Id`. A page's `<link rel="canonical">` is used only when it is on the page's own origin.

Pages become `Stream` webpage captures. Images become `Stream` image captures with the image's address, and with the page's canonical URL as `sourcePageUrl`, which the backend uses to link the image to the page. The observer keeps no history; the background remembers up to 512 image hashes per run so one image is queued once per page.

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

Image captures keep their bytes in the outbox until the server accepts them. Right before sending one, the background asks `POST /api/ingest/preflight` whether the server already stores that SHA-256. If it does, only the hash is sent. If the server answers `409` because the stored image disappeared in the meantime, the capture is sent again at once with its bytes. If preflight fails or gives any other answer, the bytes are sent.

If the browser stops the background during an upload that the server completed, the capture is sent again on the next attempt. The backend deduplicates webpages by canonical URL and images by content and source.
