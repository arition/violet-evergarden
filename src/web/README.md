# Web

The Vue 3 single-page app for the owner. From the repository root, install with `pnpm install --frozen-lockfile`, then from `src/web`:

```sh
pnpm dev            # Vite dev server
pnpm build          # type-check and build into dist/
pnpm lint           # oxlint
pnpm format:check   # oxfmt
pnpm test           # Vitest component tests
pnpm test:e2e       # Playwright tests in Chromium
pnpm test:e2e:stack # Playwright tests against the composed stack
```

The first `pnpm test:e2e` run needs a Chromium build for Playwright 1.65.1 (`pnpm exec playwright install chromium`). The browser tests build the app, serve it with `vite preview` on `http://localhost:4173`, and answer every `/api/auth`, library, curation, search, settings, direct save, thumbnail, screenshot, snapshot and live event request with synthetic fixtures inside the browser. They do not start the backend or use a database.

## Stack end-to-end tests

`pnpm test:e2e:stack` exercises the full stack without browser API mocks. It builds the Chrome and Edge extensions and the app and renderer images, starts the Compose project `violet-e2e` from `deploy/` plus the test overlay `e2e-stack/stack/compose.e2e.yml`, runs `playwright.stack.config.ts`, and removes the containers, volumes, and generated secrets afterwards, even when a test fails. Each run generates the database password, owner password, setup token, signing key, bot token, and TLS certificate in a private directory under the system temporary directory (`VIOLET_E2E_STATE_DIR` overrides it).

The overlay replaces the Telegram Bot API and the AI providers with a local Node stand-in (`e2e-stack/stack/fakeServices.ts`). Pages saved by URL are fetched from `example.com`, `example.net`, and `example.org`, so the containers need outbound internet access. The host needs OpenSSL, the Playwright Chromium build, and a Compose command: `docker compose` by default, or set `VIOLET_E2E_COMPOSE="podman compose"`. The app listens on `https://localhost:18443` and the stand-in's control API on `127.0.0.1:18099`. `VIOLET_E2E_HTTPS_PORT`, `VIOLET_E2E_HTTP_PORT`, and `VIOLET_E2E_FAKES_PORT` change the ports.

For interactive debugging, start the stack with `pnpm stack:up` (`VIOLET_E2E_SKIP_BUILD=1` reuses built images), run `pnpm exec playwright test -c playwright.stack.config.ts`, and stop it with `pnpm stack:down`. The `setup` project creates the owner once per stack, so start a fresh stack before running the suite again. Extra arguments passed to `pnpm test:e2e:stack` forward to Playwright.

## Sign-in and pairing screens

The app calls the owner auth routes described in the [backend README](../backend/README.md#owner-browser-sessions). It must be served from the same HTTPS origin as `OwnerAuth__Origin`: requests are same-origin, the browser sends the `Origin` header the backend checks, and the session lives in the backend's `HttpOnly` cookie. The app stores no credential, setup token, TOTP key, or pairing code in browser storage. On a page that is not a secure context, the screens show a notice instead of their forms.

| Route         | Purpose                                                                                       |
| ------------- | --------------------------------------------------------------------------------------------- |
| `/`           | The library workspace, described below.                                                       |
| `/items/{id}` | One capture: reader, snapshot, screenshot, promotion, favorites, notes, tags and collections. |
| `/login`      | Password sign-in, with an authenticator code step when TOTP is on, or passkey sign-in.        |
| `/setup`      | First-run owner setup with the operator's setup token. Linked from `/login`.                  |
| `/security`   | Turn on authenticator codes, register passkeys, and sign out.                                 |
| `/pair`       | Approve a browser extension's pairing request.                                                |
| `/save`       | Save a page address or an image to Vault.                                                     |
| `/settings`   | Capture settings, AI providers, and paired devices.                                           |

The backend has no route that reports whether setup has happened, so `/login` always shows the setup link. Setup sends the token only in the `X-Violet-Setup-Token` header; the backend refuses it once the owner exists.

`/security` can only add credentials. The backend has no routes to list or remove passkeys or to turn authenticator codes off, so the screen offers none. Keep the authenticator or a registered passkey available. The TOTP key appears once, as text and as an `otpauth://` URI, and the screen discards it when the owner leaves or a confirmation code fails.

### Pairing links

An extension should open `/pair#code=<approvalCode>`. Browsers do not send the fragment to the server. Before the router starts or any request is made, the app reads the code, replaces the address with a bare `/pair`, and keeps the code in memory. If the owner has to sign in first, the code is still filled in when they return in the same tab. After a reload, the owner pastes the code from the extension instead. A `<meta name="referrer" content="no-referrer">` tag keeps page URLs out of referrers, and auth requests also send no referrer.

`/pair?code=<approvalCode>`, the form in the original design, still works. The browser sends that query string when it loads the page, so a reverse proxy or the static file server can record the code in an access log. Extensions should not generate query links. The code expires after five minutes and only approves a pending request, but keep proxy logs free of query strings on `/pair` while older links may be in use.

## Library workspace

`/` lists the owner's captures, newest first, from the backend's [library routes](../backend/README.md#library-browsing). The address bar holds the view, so a filtered view can be bookmarked and the back button steps through earlier views:

| Query        | Values                                                      |
| ------------ | ----------------------------------------------------------- |
| `tier`       | `All` (default), `Vault`, `Stream`, or `Favorites`          |
| `media`      | `Everything` (default), `Webpages`, or `Images`             |
| `layout`     | `gallery` (default, masonry tiles) or `editorial` (cards)   |
| `collection` | A collection UUID from the sidebar                          |
| `tag`        | A tag UUID from the sidebar, used when no collection is set |

Unknown values fall back to the defaults. Switching layout does not reload items. The sidebar lists the first 200 collections by name and up to 100 tags with their item counts; on narrow screens a button opens it. The plus button ("New collection") opens a dialog for a name of up to 256 characters. Each collection's menu also opens with Enter or Space and offers Rename… and Delete…. Deleting asks for confirmation, removes only the collection and its memberships, and returns to all items if that collection was on screen. Every change reloads the sidebar counts. Clicking a card or its title opens the item at `/items/{id}`. **Open Original** appears only when the captured URL is `http` or `https`, and opens it in a new tab without a referrer. Stream cards also have **Promote to Vault**, in both layouts and in search results. A promoted card changes to Vault on the spot, or leaves the list when the filter shows only Stream. If promotion fails, the card says why and the button stays. Excerpts are shown as plain text. Thumbnails come from `/api/media/{assetId}/thumbnail` with the session cookie.

The page listens to `/api/events/stream`. Notices within 400 ms share one refresh of the feed and sidebar counts. The feed reads from the newest capture through the oldest one already shown, even if several pages arrived at once. It replaces the visible list only after the whole range loads. If a request fails, the previous list and its cursor stay in place. New items fade in; with reduced motion they appear without moving. The browser reconnects a dropped stream by itself. If the server refuses the stream or errors repeat, the page checks the session: it returns to sign-in if the session has ended, and otherwise reconnects after 2 seconds, doubling the wait up to a minute. A reconnect also refreshes, because the backend does not replay missed notices.

## Search

The search bar above the filters accepts text queries, images, or a click on **Find Similar** under any capture with a preview. Results replace the item list until **Clear Search** brings it back, and they follow the gallery or editorial layout.

- Text queries go to `GET /api/search`, the backend's hybrid search. It has no filters, so text results cover the whole library and the page says so.
- Paste an image into the search box, drop one on the search bar, or choose one with **Search by Image** (also the keyboard path). The page checks the type (JPEG, PNG, WebP, or GIF), the 8 MiB limit, and that only one file was given before sending the raw bytes to `POST /api/search/image`. The backend reads it in memory without storing it, and the page keeps it only to show a preview while the search is on screen. A dropped link is refused instead of fetched, so search never reaches another site.
- **Find Similar** calls `GET /api/items/{id}/similar` with the image shown on the card or hit.

Image searches use the tier and media filters and run again when they change. No search route takes a collection or tag, and the page notes that when one is selected. A new search or **Clear Search** aborts the request in flight, an answer for an older search is dropped, and every search gives up after 20 seconds. Failures show the reason and a **Try Again** button; a `401` checks the session and returns to sign-in if it has ended.

Image hits show how they matched (exact, near duplicate, or visually similar with the similarity). A hit captured on a page in the library links to that page at `/items/{id}`; a hit from a page that was not captured links to the page's `http(s)` URL in a new tab without a referrer. The item page reads `GET /api/library/items/{id}`. Its **Back to Library** link returns to the last library view in the tab, which shows the same search again.

The search stays out of the address bar and browser storage. The tab keeps the last query in memory so returning from an item page restores it, and forgets it on reload, sign-out, or session expiry. The words still travel in the `q` query string of `GET /api/search`, so configure the reverse proxy and any access logs to drop query strings on `/api/search`, as the [backend README](../backend/README.md#search-previews-and-live-events) advises, and keep request bodies of `/api/search/image` out of logs.

## Item view

`/items/{id}` reads `GET /api/library/items/{id}` and shows the capture's details, preview and original link. The page code loads on first visit, so the Markdown parser stays out of the main bundle. A Vault webpage with a stored snapshot or screenshot gets tabs for **Reader**, **Snapshot** and **Screenshot**. Tabs activate on click, Enter, or Space rather than arrow-key focus because opening the snapshot asks the server for a signed link.

- **Reader** formats `readableMarkdown` with markdown-it. Because the text comes from captured pages, each token becomes a Vue element from a fixed list, raw HTML stays visible as text, and Markdown headings move one level below the page title. Links become links only for `http(s)` targets and open in a new tab without a referrer. Images appear as an `[Image: …]` label linked to the original instead of loading, so reading sends no request to another site.
- **Snapshot** asks `POST /api/auth/signed-links/snapshot/{id}` for a link each time the tab opens. The page frames the link only if it resolves to this origin with `/api/snapshots/{id}/raw` for the item on screen and only `exp` and `sig` parameters; any other answer shows an error without displaying the URL. The iframe has an empty `sandbox` attribute, omitting `allow-same-origin` and `allow-scripts`, and `referrerpolicy="no-referrer"`. The backend adds its sandbox CSP to the response.
- **Screenshot** shows `GET /api/library/items/{id}/screenshot` with the session cookie, scrolling inside its own frame.

**Favorite** protects a Stream capture from expiry without moving it to Vault. If its expiry date has passed, removing the favorite makes the item eligible for the next cleanup. **Notes** shows the owner's searchable plain text, including notes saved from the extension. **Save Notes** replaces up to 10,000 characters. Clear the field and save to remove the notes.

A Stream capture has a "Promote to Vault" button. It calls `PUT /api/library/items/{id}/promote`, reads the item again, and moves focus to the confirmation. Tags appear in two groups. "Your tags" have a solid badge and a remove button. "Suggested by AI" tags have a dashed outline, a sparkle icon, and Accept and remove buttons; accepting turns one into your tag. "Add a tag" sends a trimmed name of up to 256 characters. The Collections section lists the collections the item belongs to; each links to the library filtered to it and has a remove button. "Choose Collections" loads the checklist in pages of 200. The item's current collections start checked. "Save Collections" sends only the changes you made, up to 100 at a time, in one `POST /api/library/items/{id}/collections`. If a chosen collection was deleted meanwhile, nothing changes, the list reloads, and the dialog says so. The tag, collection, and promotion routes are the backend's [owner curation routes](../backend/README.md#owner-curation); every change rereads the item from the server. A `401` checks the session and returns to sign-in if it has ended.

## Settings

`/settings` has three parts. Each reads its data when the page opens; a `401` checks the session and returns to sign-in if it has ended.

- **Capture** reads and replaces the Stream retention (1 to 3,650 days) and the Vault screenshot switch through `GET` and `PUT /api/settings`. The page checks the retention before sending it and moves focus to the field when it is out of range. A new retention applies to captures from then on; items already in Stream keep their expiry.
- **AI enrichment** reads `GET /api/auth/deep-enrichment/settings`. When deployment environment variables (`DeepEnrichment__Revision`, `DeepEnrichment__Vision__*`, `DeepEnrichment__Embeddings__*`) manage the providers, the page lists their origins, models, dimensions, and key status read-only, notes whether search words go to the embedding provider, and names the variables to remove so the owner can choose here instead (or shows an error alert when those variables are invalid). In owner mode, the form configures image descriptions and text embeddings. Each takes the base URL of an OpenAI-compatible API (`http://` or `https://`, such as `https://api.openai.com/v1`), the model name, and the API key choice (keep, enter a new one, or remove it); text embeddings also take the vector dimensions (1 to 4,096) and whether to send `dimensions` in requests. Before sending, the page checks that the URL is at most 2,048 characters with no user name or password, query, fragment, spaces, or backslashes, and moves focus to the first field that needs fixing. Both HTTP and HTTPS endpoints accept API keys; over HTTP a key travels unencrypted, so use HTTP only on a network you trust. Keys go only to `PUT /api/auth/deep-enrichment/settings`, are never shown again, and leave the page after saving or when it closes. A saved key stays with its canonical endpoint: changing the URL to another address switches the choice to no key with a note, while equivalent spellings (another host casing, a default port, or a missing trailing slash) keep it. Text embeddings also have **Use this provider for search queries**, which sends website and Telegram search words to the embedding provider; it starts on when text embeddings are first turned on, turns off when they are turned off, and changing it alone does not re-index Vault. **Re-index Text Embeddings** sends `POST /api/auth/deep-enrichment/rebuild`.
- **Paired devices** lists `GET /api/auth/devices`. **Revoke** asks for confirmation in a dialog, then sends `POST /api/auth/devices/{id}/revoke`, rereads the list, and moves focus to the result. Other devices stay active. New extensions are paired on `/pair`.

The backend routes are described in the [backend README](../backend/README.md#owner-settings-and-direct-save) and its [owner-managed providers](../backend/README.md#owner-managed-providers) section.

## Save to Vault

`/save` saves a page address or an image straight to Vault.

- **Save a webpage** checks that the address is a full `http` or `https` URL without a user name or password, then sends it to `POST /api/library/save/url`. The backend fetches the page with its public-address policy; the browser never requests it. The request can take up to 30 seconds.
- **Save an image** takes one JPEG, PNG, WebP or GIF of up to 16 MB, chosen with **Choose Image** (the keyboard path), pasted, or dropped. A dropped link is refused rather than downloaded. The page shows a local preview, then sends the raw bytes with their type to `POST /api/library/save/image`.

After a save, a link opens the saved item at `/items/{id}`.
