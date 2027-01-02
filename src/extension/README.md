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

This version pairs with the server, stores the Device Token, keeps an offline outbox, and runs Mode 1 passive capture: readable pages after active reading (10 seconds by default) and large images that stay in view, filtered by the privacy settings below and configured under [Capture thresholds](#capture-thresholds). It also saves to `Vault` on request: the current page from the popup, and single images from the context menu.

## Permissions

The manifest asks for `storage`, `alarms`, `scripting`, `activeTab` and `contextMenus`. `scripting` lets the background inject the passive observer and the Vault script into a tab. `activeTab` gives temporary access to the one tab where the owner opened the popup or used the context menu, which explicit saves need to read the page and take a screenshot. `contextMenus` adds **Save Image to Vault** (Firefox treats it as `menus`). Chromium shows no install warning for any of them. The manifest lists no content scripts and no host permissions, so nothing runs in web pages after install.

Host access is optional, through the `http://*/*` and `https://*/*` patterns (`optional_host_permissions` in MV3, `optional_permissions` in Firefox MV2). Settings asks for it from a click, in two separate ways:

- **Server access.** From the click on **Pair with server** or **Verify and save token**, settings asks for the single HTTPS origin the owner enters. Chromium grants that host and port. Firefox match patterns cannot include a port, so Firefox grants every port on that host. Disconnecting, or connecting to a different server, gives the old origin's access back.
- **Website access.** **Allow access to websites** under Passive capture asks for every `http:` and `https:` site, which passive capture needs to read pages and images. **Remove website access** gives it back, and the browser's own extension settings can take it away too. Without it nothing is captured passively, whatever the pause switch says, and the popup says so.

Whatever is granted, the Device Token and captures go only to the exact stored server origin.

Settings opens in a tab, because Firefox closes a popup when a permission prompt appears.

## Pairing

The owner enters the address they use to open Violet, such as `https://violet.example.net`. Plain HTTP, user names, paths, queries and fragments are refused, as the backend accepts device requests only over HTTPS at `OwnerAuth__Origin`. The default device name comes from the target browser, not the user agent.

The background calls `POST /api/auth/devices/pair-request` and opens `/pair#code=<approvalCode>` in a new tab, where the owner signs in and approves. The approval code is also shown in settings with a **Copy** button for pasting. The requester proof stays in `browser.storage.session`, which is kept in memory, and is never put in a URL or shown on a page. While settings is open the background checks `pair-exchange` every five seconds, and an alarm keeps checking every 30 seconds after it closes. It waits longer when the server sends `Retry-After`. A pending request lasts five minutes, the backend's limit, and is lost when the browser restarts. Cancelling, starting another pairing, saving a manual token or disconnecting invalidates any exchange still in flight. A late reply cannot reconnect the browser or replace the new request.

A token created in Violet's settings can be pasted instead, with a **Show** / **Hide** button to verify it before submitting. The background checks it with an empty `POST /api/ingest/preflight` before saving it.

The Device Token is saved in `browser.storage.local` (10 MB quota in Chromium, or Firefox's IndexedDB origin quota without `unlimitedStorage`). Only the background reads it; settings and the popup get redacted status through runtime messages, and the background answers only messages from the extension's own pages. By default, browsers expose `storage.local` to every extension context, including content scripts (`storage.session` is restricted to trusted extension contexts by default and holds up to 10 MB in memory). At startup the background calls `storage.local.setAccessLevel({ accessLevel: 'TRUSTED_CONTEXTS' })` where supported (Chrome and Edge 140+); Firefox does not implement `setAccessLevel` (Bugzilla 1724754), so a compromised content script in Firefox could still reach `storage.local`. The passive observer therefore never reads extension storage, holds no token, and talks to the background only through runtime messages.

Device requests omit cookies and the referrer, skip the HTTP cache and are not redirected: the background treats a redirect as a failure. The extension sends no telemetry.

## Passive capture privacy

Mode 1 passive capture is on by default once the browser is paired, and off before that. Settings has a **Pause passive capture everywhere** switch, a **Capture thresholds** form and a list of per-domain rules. The popup shows whether passive capture is on, paused, or waiting for website access.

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

The settings live in `browser.storage.local` under `violet:passiveCapture`, and only the background reads or writes them. They hold the pause switch, the rules and the capture thresholds, with no record of visited pages, and checking a tab makes no network request. A valid record from an older version has no `thresholds` field, so it gets the default thresholds and keeps its pause state. If a stored record is malformed, passive capture is paused, valid rules and thresholds are kept, and any missing or invalid threshold resets to its default; if storage cannot be read, the tab is skipped. These settings apply to passive `Stream` capture only. Explicit `Vault` saves follow their own rules.

The background runs these checks before it injects the passive observer, again on every observer request (route changes, returning to the page, and each capture), and once more right before a capture enters the outbox. Changing the pause switch or a rule, disconnecting, or removing website access also re-checks every observed tab straight away.

## Passive observation

The background injects the observer (`content-scripts/passive.js`) into a tab's top frame only when all of these hold: the tab has finished loading, it is the active tab of the focused window, the browser grants website access, and the privacy checks above allow the tab's own `tabs.Tab` record. Private, sensitive and blocked pages never run the observer. Browser pages that refuse scripts, such as extension stores, are not observed. If anything cannot be read, the tab is skipped.

The observer then asks the background for a session. The background accepts a request only from this extension's content script in the tab's top frame, with a URL equal to the tab's current URL and on the origin of the sending document. In Chromium the session is also bound to the sending document's `documentId`. A session is replaced when the observer starts again, and requests from an older one are refused.

| What                | Rule                                                                                                                                                                                                                                                                     |
| ------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| Page dwell          | Active time on one route, 10 seconds by default. Time counts while the page is visible and its window has focus; switching away pauses the count.                                                                                                                        |
| Route changes       | `popstate`, `hashchange`, the Navigation API's `currententrychange` where supported, and a URL comparison once a second. A new route starts the dwell and image counts over, asks the background again and picks up any saved thresholds.                                |
| Leaving early       | Closing the tab, loading another page or reaching a blocked route before the dwell time ends drops the pending capture.                                                                                                                                                  |
| Readable content    | Mozilla Readability on a copy of the page, converted to Markdown with Turndown, at most 1,048,576 characters. Pages with more than 30,000 elements are saved with their title only.                                                                                      |
| Excluded from pages | Form controls (`input`, `textarea`, `select`, `button` and similar), editable regions, scripts and embedded frames. Link and image addresses are cleaned as described below.                                                                                             |
| Viewport images     | `<img>` elements in the top frame whose file and on-screen box both meet the minimum image size, with at least the configured area in view for the visibility wait without a break while the page is active (300×300 pixels and 50% in view for 1.5 seconds by default). |
| Image limits        | Up to the per-route image limit (32 by default), 1,000 watched elements per page, one read at a time, 16 MiB and 15 seconds per image. JPEG, PNG, WebP and GIF only; the background checks the bytes and computes the hash.                                              |
| Pages Only domains  | Pages are captured; images are not watched.                                                                                                                                                                                                                              |

Images are read the way the page itself could read them. Same-origin images are fetched as the page, with its cookies and referrer, from the browser cache when possible, and may not redirect to another origin. Cross-origin images are fetched in CORS mode without credentials, so only servers that allow other sites to read them succeed. Images on hotlink-protected CDNs that send no CORS header, and images inside iframes, are not captured: the extension does not bypass CORS, change the referrer or forward cookies. CSS backgrounds, `srcset` candidates other than the one shown, and anything outside the viewport are never fetched.

Before an address is queued, the user name, password and fragment are removed, along with query parameters and `;jsessionid=` style path parameters that look like secrets: names containing `token`, `secret`, `password`, `session`, `signature`, `api_key` or `credential`, `X-Amz-*` and `X-Goog-*`, and `code`, `state`, `key`, `sig`, `sid`, `auth`, `otp`, `nonce`, `ticket`, `expires`, `policy` and `Key-Pair-Id`. A page's `<link rel="canonical">` is used only when it is on the page's own origin.

Pages become `Stream` webpage captures. Images become `Stream` image captures with the image's address, and with the page's canonical URL as `sourcePageUrl`, which the backend uses to link the image to the page. The observer keeps no history; the background remembers up to 512 image hashes per run so one image is queued once per page.

## Capture thresholds

The **Capture thresholds** form under Passive capture in settings sets five global limits for every site where passive capture runs. Ranges are inclusive. **Save thresholds** checks all five fields together and refuses values outside a field's range or off its step; **Reset to defaults** restores and saves the defaults below.

| Threshold                | Default     | Range              | Step        |
| ------------------------ | ----------- | ------------------ | ----------- |
| Page dwell time          | 10 seconds  | 1 to 300 seconds   | 1 second    |
| Image visibility wait    | 1.5 seconds | 0.5 to 30 seconds  | 0.1 seconds |
| Image visible area       | 50%         | 10% to 100%        | 1%          |
| Minimum image size       | 300 pixels  | 50 to 4,096 pixels | 1 pixel     |
| Maximum images per route | 32          | 1 to 200           | 1           |

Minimum image size applies to both width and height, in the image file and as rendered on the page. At 100% visible area, images taller than the viewport cannot fit on screen at once and may never be captured.

In storage, the two time fields use milliseconds so all five thresholds are integers; the background sends them to the observer, which never reads storage. Saved changes take effect on the next page load or single-page route change, or when observation starts after being off. A route already being observed finishes with the thresholds it started with, even if the owner switches tabs and comes back. Pausing capture or changing a domain rule still applies to the current route straight away.

## Explicit Vault saves

Explicit saves run only from the owner's click, on the tab that click came from. They do not use the passive capture settings, so a page on a `Block Domain`, a sign-in or banking page, or a page on the local network can still be saved on purpose. They are refused, with a message saying why, in private and incognito windows (judged from the browser's own `tabs.Tab` record, as for passive capture), on pages that are not `http:` or `https:` (browser, extension and store pages), and on the paired Violet server's own host. A save uses the pairing that was active when it started. If you disconnect or pair again before the page or image is ready to queue, the save fails. Check the connection before saving again.

**Save to Vault** in the popup reads the active tab of the popup's window once, when the popup opens, and shows its title with **Tags** (comma-separated, up to 32 tags of up to 256 characters) and **Notes** (up to 10,000 characters). On save, the background checks that the tab is still active at the address the popup showed, injects the Vault script (`content-scripts/vault.js`) into its top frame and sends it commands. In Chromium the commands go to the exact document the script was injected into. The capture is a `Vault` webpage with:

| Field                 | What it holds                                                                                                                          |
| --------------------- | -------------------------------------------------------------------------------------------------------------------------------------- |
| `url`, `canonicalUrl` | The tab's address, cleaned as for passive capture, and the page's same-origin canonical link                                           |
| `readableMarkdown`    | Readable content, extracted as for passive pages                                                                                       |
| `htmlSnapshot`        | A single-file HTML archive of the page as it is now, described below                                                                   |
| `visualSnapshot`      | A full-page screenshot, only while visual snapshots are on in Violet's settings                                                        |
| `tags`, `notes`       | What the owner typed. The server adds the tags as manual tags, keeping the item's other tags, and non-blank notes replace earlier ones |

The HTML archive copies the live page into an inert document, where nothing loads or runs, and then:

- drops scripts, `noscript`, templates, frames, plugins, video and audio, `canvas`, `base`, `meta` refresh and CSP tags, form fields (`input`, `textarea`, `select`, `option`, `output`), editable regions, event handler attributes, and attributes that load or submit (`srcset`, `poster`, `action`, `formaction`, `ping` and similar);
- keeps cleaned `http:` and `https:` addresses on links and the canonical link, and in-page `#` references, and drops every other address;
- inlines, as `data:` URLs, the images the page has finished loading, stylesheets (including rules added by script, and `@import` up to three levels), and images and fonts referenced from CSS, `style` attributes and `image-set()`.

Resources are read the way the page itself could read them, as described under passive observation: same-origin with the page's cookies, cross-origin only through CORS without credentials. A resource the page cannot read, such as an image on a hotlink-protected CDN, is left out of the archive. Each resource may be up to 8 MiB; six are read at a time, up to 600 in total, with 10 seconds each and 45 seconds overall. The archive must fit the backend's 16 MiB: resources that no longer fit are left out, and a page whose markup alone is too large, or that has more than 100,000 elements, is not saved. Open shadow roots, iframes and canvas drawings are not archived.

Before the save, the background asks the server whether screenshots are required with an empty `POST /api/ingest/preflight`, and remembers the answer for the current pairing. Verifying a manual token and checking an image hash also update that setting. If the server cannot be reached, the extension uses the last answer for this pairing. With no answer yet, it saves the page without a screenshot. If the server later requires one, the outbox keeps the page as a conflict. While screenshots are on, a save either carries a full-page screenshot or fails with a message; it never stores a cropped one.

| Browser      | How the screenshot is taken                                                                                                                                                                                                     |
| ------------ | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| Firefox      | One `tabs.captureVisibleTab` call with a `rect` covering the whole document (Firefox 82+, and 126+ for `activeTab`). The page does not scroll.                                                                                  |
| Chrome, Edge | The page scrolls tile by tile, each tile is captured at least 600 ms after the last to stay within Chromium's two captures a second, and the tiles are stitched. The owner's scroll position is restored, even after a failure. |

Pages up to 8,192 by 16,384 CSS pixels are captured, in at most 48 tiles and 90 seconds; larger pages fail with a message suggesting to turn screenshots off. Before and after every capture the tab must still be the window's active tab at the same address, outside a private window, and in Chromium each scroll goes to the same document; otherwise the save fails. The image is drawn at up to the device pixel ratio, within 32 megapixels, and encoded as WebP (PNG where WebP encoding is missing) within 16 MiB. In stitched screenshots, fixed and sticky elements such as headers appear in every tile, and content that loads or animates on scroll may be missing or caught mid-change.

**Save Image to Vault** appears in the context menu of images on `http:` and `https:` pages. The background accepts only its own menu item for an image, checks that the tab still shows the page that was clicked, and injects the Vault script into the frame the image is in. The script reads the image only if an `<img>` in that document shows exactly the clicked address, so no other address is fetched, and reads it with the page's access as above. An image the page cannot read is reported, not fetched another way. The background checks the bytes (JPEG, PNG, WebP or GIF, up to 16 MiB), computes the SHA-256, and queues a `Vault` image with the image's cleaned address, the page's address (or its same-origin canonical link, for images in the top frame) as `sourcePageUrl`, and the tab's title. The toolbar button of that tab then shows a check mark or `!`, with a tooltip naming any problem; the browser clears it when the tab navigates. Images in frames from another site need website access, since `activeTab` covers only the tab's own site.

## Offline outbox

The outbox writes each capture to IndexedDB (`violet-outbox`) before upload. It adds a random UUID (`captureId`) and the UTC time it queued the capture (`capturedAt`, in ISO 8601) to the JSON request for both pages and images. Retries and transfers to a new pairing keep both values. Captures already queued by older versions keep their original bodies.

The background sends captures oldest first to `/api/ingest/webpage` or `/api/ingest/image` with `Authorization: Bearer ve_pat_...`. Sending starts when a capture is queued, when the background starts, when the owner presses **Send now**, and when the retry alarm fires. Only one drain runs at a time.

| Limit                    | Value   |
| ------------------------ | ------- |
| Captures                 | 500     |
| Serialized capture size  | 64 MiB  |
| Total serialized storage | 256 MiB |

A full outbox refuses new captures and keeps the ones already queued. The 64 MiB limit matches the backend's capture body limit.

| Server answer                                 | What the outbox does                                                         |
| --------------------------------------------- | ---------------------------------------------------------------------------- |
| `2xx`                                         | Deletes the capture and continues.                                           |
| `400`, `413`, `415`                           | Keeps the capture out of sending and continues. The owner can discard it.    |
| `409`                                         | Keeps the capture until the owner retries conflicts or discards it.          |
| `401`                                         | Deletes the token and stops. Settings asks the owner to pair again.          |
| No connection, redirect, `408`, `429`, `5xx`  | Stops and retries after 30 seconds, doubling up to 30 minutes, with jitter.  |
| Other `4xx`, including `403` and `404`        | Stops and retries on the same schedule. Settings asks the owner to check it. |
| Browser access to the server origin withdrawn | Stops without retrying until the owner allows access again in settings.      |

For a Vault page conflict, check **Save a full-page screenshot with Vault pages** in Violet’s capture settings. A page saved with a screenshot can conflict if screenshots are now off. A page saved without one can conflict if they are now required. Once the setting matches the saved page, choose **Retry conflicts** under **Offline outbox** in extension settings. This requeues only conflicts for the current connection. It keeps the original archive and screenshot bytes and never takes a new screenshot. **Send now** skips unresolved conflicts. If the server returns another `409`, the capture waits for another explicit retry.

`Retry-After` lengthens the wait when the server asks for more time. Settings shows reasons and counts but never captured content or server error text.

Each capture is bound to the server origin and pairing that were current when it was queued. After a revocation, a disconnect or a switch to another server, those captures are held: they are never sent automatically. Settings lists them by origin. Captures for the server the extension is connected to now can be sent with the current connection; captures for any other origin can only be discarded.

Image captures keep their bytes in the outbox until the server accepts them. Right before sending one, the background asks `POST /api/ingest/preflight` whether the server already stores that SHA-256. If it does, only the hash is sent. If the server answers `409` because the stored image disappeared in the meantime, the capture is sent again at once with its bytes. If preflight fails or gives any other answer, the bytes are sent.

Before the first upload in a batch, the background sets a repeating recovery alarm. If the browser stops the worker mid-upload, the alarm wakes it to resume delivery with the same capture IDs. A failed attempt replaces that alarm with the scheduled retry, and an early wake still respects the retry time. When the queue drains, the alarm is cleared.
