# Web

The Vue 3 single-page app for the owner. From the repository root, install with `pnpm install --frozen-lockfile`, then from `src/web`:

```sh
pnpm dev            # Vite dev server
pnpm build          # type-check and build into dist/
pnpm lint           # oxlint
pnpm format:check   # oxfmt
pnpm test           # Vitest component tests
pnpm test:e2e       # Playwright tests in Chromium
```

The first `pnpm test:e2e` run needs a Chromium build for Playwright 1.65.1 (`pnpm exec playwright install chromium`). The browser tests build the app, serve it with `vite preview` on `http://localhost:4173`, and answer every `/api/auth`, library, thumbnail and live event request with synthetic fixtures inside the browser. They do not start the backend or use a database. Tests against the running stack are part of the end-to-end verification task.

## Sign-in and pairing screens

The app calls the owner auth routes described in the [backend README](../backend/README.md#owner-browser-sessions). It must be served from the same HTTPS origin as `OwnerAuth__Origin`: requests are same-origin, the browser sends the `Origin` header the backend checks, and the session lives in the backend's `HttpOnly` cookie. The app stores no credential, setup token, TOTP key, or pairing code in browser storage. On a page that is not a secure context, the screens show a notice instead of their forms.

| Route       | Purpose                                                                                |
| ----------- | -------------------------------------------------------------------------------------- |
| `/`         | The library workspace, described below.                                                |
| `/login`    | Password sign-in, with an authenticator code step when TOTP is on, or passkey sign-in. |
| `/setup`    | First-run owner setup with the operator's setup token. Linked from `/login`.           |
| `/security` | Turn on authenticator codes, register passkeys, and sign out.                          |
| `/pair`     | Approve a browser extension's pairing request.                                         |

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

Unknown values fall back to the defaults. Switching layout does not reload items. The sidebar lists collections and tags with their item counts; on narrow screens a button opens it. Item titles link to the captured original only when its URL is `http` or `https`, and open it in a new tab without a referrer. Excerpts are shown as plain text. Thumbnails come from `/api/media/{assetId}/thumbnail` with the session cookie.

The page listens to `/api/events/stream`. A notice schedules a refresh of the first page and the sidebar counts 400 ms later, and further notices in that window share it. The refresh keeps the pages already loaded and their cursor, so "Load More" neither repeats nor skips items. New items fade in; with reduced motion they appear without moving. The browser reconnects a dropped stream by itself. If the server refuses the stream or errors repeat, the page checks the session: it returns to sign-in if the session has ended, and otherwise reconnects after 2 seconds, doubling the wait up to a minute. A reconnect also refreshes, because the backend does not replay missed notices.
