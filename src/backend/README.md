# Backend

Use the .NET 10 SDK. From `src/backend`:

```sh
dotnet build
dotnet test
```

`Violet.Core` has no external dependencies. `Violet.Infrastructure` holds the EF Core schema, migrations, blob storage, image processing, capture, curation, and retention services. `Violet.Api` hosts ASP.NET Core. The default test run exercises the API in memory and on ephemeral loopback ports, and skips the opt-in PostgreSQL tests.

Image decoding and encoding use [NetVips](https://github.com/kleisauke/net-vips) (MIT) with the libvips binaries from the `NetVips.Native` packages (libvips is LGPL-3.0-or-later; each package lists its bundled libraries in `THIRD-PARTY-NOTICES.md`). The binaries cover Windows, macOS, and glibc or musl Linux on x86-64 and ARM64; no system libvips is needed. `RasterCodec` blocks every libvips loader except JPEG, PNG, WebP, and GIF, picks the loader from the file signature, fails on decoder errors, and disables the libvips operation cache. Resizing for thumbnails, perceptual hashes, and model inputs runs in managed code with fixed bicubic, triangle, box, and Lanczos3 filters so stored hashes stay stable across platforms. Debug and Release builds need no license key.

## Apply migrations

Use PostgreSQL 17 with pgvector installed, such as `pgvector/pgvector:pg17`. Set `ConnectionStrings__Violet` to the intended database's Npgsql connection string (`Host=...;Port=...;Database=...;Username=...`). Supply the password separately via `PGPASSWORD` or a PostgreSQL passfile. The migration role needs permission to create tables and enable `vector` unless the extension is already enabled.

From `src/backend`:

```sh
dotnet tool restore
dotnet ef database update --project Violet.Infrastructure --startup-project Violet.Api --configuration Debug
```

The API does not apply migrations at startup. The migrations do not seed an owner or credentials.

To run the PostgreSQL tests, apply the migrations to a fresh, disposable database first. Set `VIOLET_TEST_POSTGRES` to that database's connection string, then run `dotnet test --configuration Debug`. Owner setup and authentication tests apply migrations in temporary schemas they create and remove; the test database role needs permission to create schemas. Other schema tests roll back their writes. Blob lifetime, capture, curation, and retention tests commit and clean up their own rows, including temporary capture settings.

## Set up the owner

Apply all migrations before starting the API. Initialize the owner either from an environment seed or through interactive setup.

With an environment seed, inject `OwnerBootstrap__Password` into the API process through your deployment's secret manager. The API creates the owner before accepting requests. An invalid seed prevents startup on an uninitialized database, and the database must be reachable whenever the seed is set. The seed never replaces credentials and does not create a browser session. Remove the seed from the deployment and restart after setup.

For interactive setup, leave `OwnerBootstrap__Password` unset. Generate 32 random bytes encoded as hexadecimal (for example, with `openssl rand -hex 32`) and inject the 64 characters as `OwnerBootstrap__SetupToken`. Send `POST /api/auth/setup` over HTTPS with the token in `X-Violet-Setup-Token` and a JSON object with a `password` string. Success returns `204` and an `HttpOnly`, `Secure`, `SameSite=Lax` `__Host-violet_session` cookie. The server stores only the cookie token's SHA-256 digest and expires the session after 12 hours. The same cookie works with the browser session routes once they are enabled. Remove the setup token from every instance and restart after setup.

Use a unique password of at least 15 characters and at most 1,024 UTF-8 bytes. Setup preserves spaces and case and stores a salted Argon2id hash. Keep the seed, setup token, password, and cookie out of source control, command-line arguments, URLs, and logs. Use a trusted HTTPS client that reads secrets from protected input. Do not log setup headers or bodies at the reverse proxy.

Interactive setup is off without a deployment token. If a reverse proxy terminates TLS, set `OwnerBootstrap__TrustedProxy` to its exact source IP as seen by the API. Keep the API listener private and use TLS on the proxy-to-API hop if it crosses a shared network. Configure the proxy to drop any client `X-Forwarded-Proto` and set it from the actual connection. Do not enable `ASPNETCORE_FORWARDEDHEADERS_ENABLED` with interactive setup. The app accepts no forwarded client IP for setup and limits authorized attempts and failed token attempts separately to five per minute per API process. A throttled response is `429` with `Retry-After`. During setup, restrict network access at the edge where possible.

The owner's credentials and the permanent setup lock commit together. Once setup completes, later setup calls are forbidden (`403`), even after a restart or if the owner row is removed. Preserve `owner_bootstrap_completion` in database backups. Restoring a backup made before setup restores the initial state, so keep setup secrets unset unless deliberately initializing a new database.

## Owner browser sessions

Set `OwnerAuth__Origin` to the browser-facing HTTPS origin, for example `https://violet.example.net`. Use the exact DNS name, with a port only when it is not `443`, and omit the trailing slash. The hostname is also the WebAuthn relying-party ID. The routes below are disabled when this setting is absent. Use the same origin for setup if the browser should retain its setup cookie. Changing the hostname requires registering new passkeys.

Use direct HTTPS or set `OwnerAuth__TrustedProxy` to the exact source IP of the TLS proxy as seen by the API. The proxy must preserve the original `Host`, replace both `X-Forwarded-For` and `X-Forwarded-Proto` with the client address and actual scheme, and keep the API listener private. The API accepts one hop from that proxy and does not use a forwarded host. Disable `ASPNETCORE_FORWARDEDHEADERS_ENABLED`. The setup endpoint still uses its separate `OwnerBootstrap__TrustedProxy` configuration. Do not log auth headers, cookies, or request or response bodies at the proxy.

All routes below are under `/api/auth`. POST requests require the configured `Origin` header. Send JSON for requests that have a body. Responses are not cached.

| Method and route                 | Request                                               | Success                                                                                      |
| -------------------------------- | ----------------------------------------------------- | -------------------------------------------------------------------------------------------- |
| `POST /login`                    | `{"password":"..."}`                                  | `204` and a session cookie, or `202` with `{"totpRequired":true}` and a continuation cookie. |
| `POST /login/totp`               | `{"code":"123456"}` with the login continuation       | `204` and a session cookie.                                                                  |
| `GET /session`                   | Session cookie                                        | `204` if the session is active.                                                              |
| `POST /logout`                   | Session cookie                                        | `204`; revokes the current session.                                                          |
| `POST /totp/start`               | Session cookie and `{"password":"..."}`               | `200` with a one-time `secret` field (Base32).                                               |
| `POST /totp/confirm`             | Same session, enrollment cookie and `{"code":"..."}`  | `204`; enables TOTP for password login.                                                      |
| `POST /passkey/register/options` | Session cookie, `password`, and `totpCode` if enabled | `200` with credential creation options and a registration cookie.                            |
| `POST /passkey/register/verify`  | Same session, registration cookie and credential JSON | `204`; saves the passkey.                                                                    |
| `POST /passkey/assert/options`   | No body                                               | `200` with credential request options and an assertion cookie.                               |
| `POST /passkey/assert/verify`    | Assertion cookie and credential JSON                  | `204` and a session cookie.                                                                  |

Decode the options with `PublicKeyCredential.parseCreationOptionsFromJSON()` or `parseRequestOptionsFromJSON()` before calling `navigator.credentials.create()` or `get()`. Send the resulting credential's `toJSON()` output to the matching verify route. Passkeys must be discoverable and perform user verification. Up to 16 passkeys can be registered. A valid passkey assertion does not require a password or TOTP code.

To enroll TOTP, set `OwnerAuth__TotpKeyDirectory` to an existing absolute path on a persistent, restricted volume outside the database and blob directory. Give only the API identity and authorized operators access. ASP.NET Core Data Protection writes its keys there; protect the volume and its backups as secrets. Keep the directory across restarts and back it up separately from the database. Enroll the secret in an authenticator using six digits, SHA-1 and a 30-second period. Wait for a new code after enrollment or any other successful TOTP check: an accepted time step cannot be used again. If the key ring is unavailable, enrollment and TOTP verification fail. This API does not support removing or recovering TOTP; keep access to the authenticator or a registered passkey and retain the key ring.

Sessions expire after 12 hours without renewal. Expired or revoked cookies receive `401` and are cleared. Ceremony cookies expire after three minutes and the server consumes each on the first verification attempt. Start over if verification fails or the API process restarts. In a replicated deployment, route both steps of a ceremony to the same API process and apply additional throttling at the edge. Sessions, passkeys and accepted TOTP time steps are stored in PostgreSQL.

`OwnerAuth__AttemptsPerMinute` sets the per-client-IP quota (default `10`, allowed `2` to `60`). The quota counts login, TOTP, WebAuthn, device approval and manual device issuance requests, including ceremony starts and successes. Each API process also admits at most 120 such requests per minute and allows four of them in flight. Other owner requests, such as session checks and workspace reads, have no in-flight cap. A throttled request returns `429` with `Retry-After`.

## Browser extension device tokens

Configure `OwnerAuth__Origin` and, if needed, `OwnerAuth__TrustedProxy` as described above. Both pairing and device capture require HTTPS on that host and port. The API accepts an HTTPS scheme from a trusted proxy only under the same single-hop policy as owner login. Do not log Authorization or Cookie headers, pairing or token request bodies, or responses from the routes below.

All device routes are under `/api/auth/devices`. The owner routes require an active browser session cookie. Owner POST requests also require the exact `Origin` used for login. The extension pairing steps use JSON and ignore cookies. Send those requests, and subsequent captures, from the extension background context with permission for the server origin. The API does not enable CORS for web pages or extension content scripts.

| Method and route        | Who can call it | Request                          | Success                                                                       |
| ----------------------- | --------------- | -------------------------------- | ----------------------------------------------------------------------------- |
| `POST /pair-request`    | Extension       | `{"name":"Firefox on laptop"}`   | `200` with `approvalCode`, `requesterProof`, and `expiresAt`.                 |
| `POST /pair-approve`    | Owner           | `{"approvalCode":"..."}`         | `204` for a live request that has not already been approved.                  |
| `POST /pair-exchange`   | Extension       | `{"requesterProof":"..."}`       | `202` while awaiting approval; `200` with `device` and `token` once approved. |
| `POST /token`           | Owner           | `{"name":"Chromium on desktop"}` | `200` with `device` and `token` for manual transfer to an extension.          |
| `GET /api/auth/devices` | Owner           | No body                          | `200` with device metadata and revocation timestamps, omitting credentials.   |
| `POST /{id}/revoke`     | Owner           | No body                          | `204` after revoking that device.                                             |

Device names are trimmed and limited to 128 characters. Share only the `approvalCode` with the owner; the extension keeps `requesterProof` private. Do not put requester proofs or tokens in URLs. Expired or consumed proofs return `401` on exchange. The API returns the bearer only on manual issuance or the first successful exchange, so store it in the extension when received. If the exchange response is lost, start a new pairing and revoke the unused device from the list. Pending requests expire after five minutes and do not survive a process restart. In a replicated deployment, route all three pairing steps to the same API process. Each process accepts up to 128 outstanding pairings and limits start and exchange together to 30 requests per client IP per minute, 120 per process per minute, and four concurrent requests. Poll no more than once every five seconds and respect `Retry-After` on `429`.

The bearer is long-lived and has the `capture` scope. Send `Authorization: Bearer ve_pat_...` to `POST /api/ingest/preflight`, `/api/ingest/image`, or `/api/ingest/webpage`. These routes do not accept an owner session cookie in place of the header. A device token cannot manage devices or use other owner APIs. PostgreSQL stores only the bearer digest; each capture request checks the digest, scope and revocation. After revocation, the next request with that token returns `401` without affecting other devices or owner sessions. Requests already authorized before revocation can finish.

## Set up the Telegram bot

Create a dedicated bot with [@BotFather](https://t.me/BotFather) using `/newbot`. Use `/setjoingroups` to disallow group invites and leave inline mode off. Only one backend instance should poll with a given bot token. If switching an existing bot from webhooks, remove its webhook with [`deleteWebhook`](https://core.telegram.org/bots/api#deletewebhook) first.

You can manage the bot from `/settings` (`Owner` mode) or through environment variables (`Deployment` mode). Setting `TelegramBot__OwnerSettings__KeyDirectory` alongside `TelegramBot__Token` or `TelegramBot__OwnerUserId` puts the bot in `Unavailable` mode with `Blocked` status and leaves polling off. For a container, pass these variables to the `app` service's environment; setting them in the host shell alone leaves Compose unchanged.

### Pair from the website

Leave `TelegramBot__Token` and `TelegramBot__OwnerUserId` unset, and set `TelegramBot__OwnerSettings__KeyDirectory` to an existing absolute path on a dedicated, persistent volume writable by the API, as for the TOTP key ring. ASP.NET Core Data Protection writes its keys there when you save a token so the API can decrypt the ciphertext in PostgreSQL. Restrict access to the directory and back it up separately from the database as a secret. Without this directory, `/settings` cannot store a bot token; if the keys are missing later, status becomes `Blocked` until you restore them or remove the bot.

1. Sign in, open `/settings`, and save the token from BotFather under Telegram bot. Violet verifies the token with Telegram and rejects bots with an active webhook.
2. Select `Start Pairing`. Open the `t.me` deep link from your Telegram account and tap `Start`, or copy `/start <code>` from the page and send it in a private chat with the bot. Keep the link and code private; both carry the same one-time code, which expires after five minutes.
3. Confirm that the bot replies in Telegram and `/settings` shows `Running`. Until pairing completes, the bot ignores every message except a valid pairing command in a private chat.

From `/settings` you can rotate the token, unpair the account, or remove the bot without restarting the backend. Saving a new token for the same bot keeps the paired account; saving one for a different bot clears it.

### Set credentials in the environment

Leave `TelegramBot__OwnerSettings__KeyDirectory` unset. Setting either `TelegramBot__Token` or `TelegramBot__OwnerUserId` makes the Telegram section on `/settings` read-only, and polling requires both values.

1. Send the bot a private message from your owner account. Before starting Violet's poller, call the Telegram Bot API's [`getUpdates`](https://core.telegram.org/bots/api#getupdates) from a trusted HTTPS client and read `message.from.id` on that message. Copy that numeric user ID; usernames, phone numbers, bot IDs, and forwarded sender IDs are rejected. Telegram puts the token in the Bot API URL, so pick a client that omits request URLs and command history.
2. Inject `TelegramBot__Token` from your deployment's secret manager and set `TelegramBot__OwnerUserId` to the owner's positive decimal user ID in the backend process environment. Restart the backend after changing either value, or remove both variables and restart to turn the bot off.

### Use the bot

In the owner's private chat, send `/help` or `/start` for a capture and search guide. The worker ignores messages and callbacks from other senders, edited messages, group and channel updates, and inline-mode callbacks.

With the database and `Ingestion__BlobRoot` configured, send an HTTP(S) link, a photo, or a JPEG, PNG, WebP, or GIF file to save it to Vault. You can also forward a post with a link or image. The bot saves one item per message: an image takes precedence over its caption, and otherwise the first HTTP(S) link is used. Pages use the same destination checks and snapshot settings as [bare URL capture](#bare-url-capture). Photos use the largest size Telegram supplies. Send an image as a file to preserve its original bytes. Image downloads are limited to 16 MiB and are checked before storage.

Each Telegram capture uses the bot, chat and message IDs to recognize redelivery. The bot retries a temporary capture failure once, after one second. A failed confirmation does not repeat the save. If the bot cannot confirm the outcome, check the library before resending the message.

Send `/search <query>` for up to five ranked matches from Stream and Vault. The bot uses the same hybrid search as the web workspace. The Settings toggle (`sendsSearchQueries`) controls whether the embedding provider receives `/search` text. In `Deployment` mode, `HybridSearch__AllowExternalQueryEmbeddings` controls it instead. Caption a photo with `/similar` or reply `/similar` to a photo or image document in the private chat. The bot searches locally without saving the query image. Query downloads are limited to 8 MiB and use the same pixel limits as web image search.

Capture confirmations and search results offer `Open Original` when a URL is available. Image matches include a separate `Source Page` link when one was recorded. To get `View Snapshot` on pages and `View Image` on images, configure the HTTPS `OwnerAuth__Origin` and `SignedLinks__SigningKey` under [Signed snapshot and media links](#signed-snapshot-and-media-links). Open the links on a device that can reach that origin. The links expire after five minutes.

Use `Find Similar` to search using a result's stored image. Tap `Add Tag` and reply directly to the bot's prompt with one tag. `Delete` first asks you to confirm permanent removal. Action buttons last up to 15 minutes; tag replies and delete confirmations last up to five minutes and can be used once. These actions expire on restart; run the search again for fresh buttons. Deletion commits metadata before cleaning up files, and shared files are kept. If the process stops after the commit or cleanup fails twice, unreferenced files may remain.

### Polling and token errors

By default the worker connects over outbound HTTPS to `api.telegram.org` on port `443` and exposes no inbound port or webhook route. To use a self-hosted [Bot API server](https://github.com/tdlib/telegram-bot-api) or the local stand-in that the stack end-to-end tests run, set `TelegramBot__ApiBaseUrl` in the deployment environment to its HTTP(S) origin, such as `http://bot-api:8081`. The API uses that origin for polling, file downloads, and token checks on `/settings`. A value with a path, query, fragment, or user info puts the bot in `Blocked` status and leaves polling off. Bot API URLs include the token and serve file downloads, so use HTTPS unless the server sits on a private network you trust.

Polls wait up to 25 seconds for at most 20 updates, with a 35-second HTTP deadline. Transient failures back off from 1 to 30 seconds; a Telegram rate-limit hint can extend the wait to 60 seconds. If Telegram rejects the token, polling stops and `/settings` shows `Auth error` until you save a new token on `/settings` or replace `TelegramBot__Token` and restart the backend. Revoke an exposed token in BotFather before replacing it. Keep it out of source control, command-line arguments, and logs. Leave wire-level logging off for Bot API traffic because request paths carry the token and responses contain messages.

## Signed snapshot and media links

Configure `OwnerAuth__Origin`, the trusted HTTPS proxy if needed, and `Ingestion__BlobRoot` as described in this README. Generate a dedicated 32-byte random signing key (for example, `openssl rand -hex 32`) and inject its 64 lowercase hexadecimal characters as `SignedLinks__SigningKey` from your deployment's secret manager. Use the same key on every API instance. Keep it out of source control and logs. If the key is absent or invalid, authenticated issuance returns `503` and signed reads return `401`. Replacing the key and restarting all instances invalidates links issued with the old key.

Send `POST /api/auth/signed-links/{kind}/{id}` with no body, an active owner session cookie and the exact configured `Origin` header. The response is `200` with an origin-relative `url` string. Resolve that string against `OwnerAuth__Origin` when an absolute URL is needed.

| Kind       | ID                      | Signed GET route          | Content                                               |
| ---------- | ----------------------- | ------------------------- | ----------------------------------------------------- |
| `snapshot` | Vault webpage item UUID | `/api/snapshots/{id}/raw` | Archived single-file HTML                             |
| `media`    | Image asset UUID        | `/api/media/{id}/raw`     | Original JPEG, PNG, WebP or GIF; no SVG or thumbnails |

Each link expires after five minutes and can be reused until expiry. The `exp` query parameter is a UTC Unix timestamp in seconds. The `sig` parameter is the lowercase hex HMAC-SHA256 of `kind:lowercase-uuid:exp` in ASCII, using the UUID's hyphenated form. Signed GETs require HTTPS on the configured host and port and do not require a cookie, bearer header or `Origin`. An unsigned, invalid or expired link returns `401`; a valid link to a missing, unsupported or corrupt blob returns `404`. The UUID selects the stored resource, never a path or a blob digest.

Snapshot responses include a sandbox CSP that allows inline styles, `data:` fonts, and `data:` or `blob:` images. Scripts and same-origin access are disabled. Also use an empty `sandbox` attribute on the embedding iframe. Signed reads use `no-store`, `no-referrer` and `nosniff` headers. Treat a signed URL as a bearer credential. The API suppresses built-in request start and finish logs that would include query strings. Configure proxies, tracing and any access logs to omit query strings on signed reads and response bodies on issuance. Sharing a link gives the recipient access until it expires; logging out does not revoke it.

## Capture API

For extension capture, use the device bearer described above. To exercise capture or curation without credentials, set `ASPNETCORE_ENVIRONMENT=Development`, `Ingestion__EnableDevelopmentEndpoints=true`, and `Ingestion__BlobRoot` to the absolute path of a trusted blob directory. Use a direct loopback Kestrel listener such as `ASPNETCORE_URLS=http://127.0.0.1:5100` and the migrated database from the previous section. Do not expose or proxy this listener. The Development routes require a loopback peer and loopback HTTP Host and are disabled when automatic ASP.NET Core forwarded headers are enabled. On the three device capture routes, `Authorization`, `Forwarded`, `X-Forwarded-For`, `X-Forwarded-Host`, or `X-Forwarded-Proto` disables the loopback bypass. The owner's browser session can promote items, set favorites, edit notes, change tags, and manage collections through the [owner curation routes](#owner-curation), and save URLs and images to Vault through [direct save](#owner-settings-and-direct-save).

| JSON POST               | Request                                                                                                                                                                                                                                                                                                                                    | Success                                                                                           |
| ----------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ | ------------------------------------------------------------------------------------------------- |
| `/api/ingest/preflight` | `sha256Hashes` and/or `canonicalUrls` arrays. `{}` reads the current screenshot setting.                                                                                                                                                                                                                                                   | `images` (`sha256`, `present`), `urls` (`canonicalUrl`, `present`), and `visualSnapshotsEnabled`. |
| `/api/ingest/image`     | `tier`, `sha256` and/or `bytes`; optional `url`, `canonicalUrl`, `sourcePageUrl`, `referrerUrl`, and `title`.                                                                                                                                                                                                                              | `id`, effective `tier`, and `expiresAt` (`null` for Vault).                                       |
| `/api/ingest/webpage`   | `tier`, `url`; optional `canonicalUrl`, `referrerUrl`, `title`, `readableMarkdown`, and `images`. Vault saves supply any required missing `htmlSnapshot` and `visualSnapshot`, and may add `tags` and `notes`. Each `images` entry has `sha256` and/or `bytes`, a `role` (`Primary`, `Embedded`, or `Viewport`), and optional `sourceUrl`. | Same as image capture.                                                                            |
| `/api/ingest/url`       | `url` only. The server fetches the page and archives it to Vault.                                                                                                                                                                                                                                                                          | Same as image capture.                                                                            |

Use `Stream` or `Vault` for `tier`. Digests are lowercase SHA-256 hex. `bytes` and `visualSnapshot` are Base64 strings. For a known image, omit `bytes` and submit only its digest and capture metadata. For a new image, send the bytes; the server checks any supplied digest against them. Preflight is advisory. If an asset is gone at capture time, retry with bytes. If a stored file is corrupt or missing while its asset row remains, restore the file before retrying. A known URL does not skip a Vault save or update.

For `/api/ingest/image` and `/api/ingest/webpage`, generate a fresh non-empty UUID in `captureId` for each save. Reuse it only for retries, including a retry with image bytes after preflight. The first successful transaction stores a receipt with the two IDs, server ingestion time, and original expiry. A retry returns the original result without changing the library, even after deletion. Receipts contain no captured content and remain after item removal. Older clients can omit the ID, but their retries count as new saves.

Send the optional `capturedAt` as an ISO 8601 timestamp with an offset. New items use that time unless it lies in the future, in which case they use server time. Resaving keeps the original capture time. Stream retention starts at ingestion, so offline time does not shorten it.

Only HTTP(S) URLs are accepted. Canonical URLs drop fragments and default ports; path and query remain part of the identity. Webpages deduplicate by canonical URL. Images deduplicate by exact asset, canonical image URL, and source page context. Send the webpage's canonical URL as `sourcePageUrl` to link the image to that page in either capture order. A Vault resave upgrades the matching Stream item in place and clears its expiry; subsequent Stream captures cannot demote it. `stream_ttl_days` in `system_settings` holds the Stream retention as a JSON integer from 1 to 3650 (default 30); the owner changes it through [owner settings](#owner-settings-and-direct-save).

A Vault webpage needs a single-file HTML document unless it already has one. For `/api/ingest/webpage`, clients inline resources before submitting `htmlSnapshot`. The server checks the document shape and encodes it as UTF-8; it serves the HTML unchanged only through the sandboxed signed route. The `visual_snapshots_enabled` setting (JSON boolean, default `false`) permits client-generated full-page PNG/WebP screenshots and requires one if a Vault save is missing it. Omitting an existing snapshot retains it. A later Vault save can supply a screenshot requested at promotion even if the setting has since been switched off. Stream captures cannot carry snapshots.

A Vault webpage save may carry up to 32 `tags` and `notes` of up to 10,000 characters. Each tag is trimmed and must be a non-blank name of at most 256 characters without NUL, as in curation; one invalid tag rejects the whole capture with `400`. The tags are added as manual tags in the capture's transaction, keeping the item's other manual tags. Replacing the primary image removes suggestions from the old image, but keeps any tags the owner accepted. Notes are trimmed; non-blank notes replace the item's notes, and blank notes leave them unchanged. Stream captures with tags or notes return `400`.

Preflight accepts up to 64 hashes and 64 URLs in a 128 KiB JSON body. Captures accept up to 32 webpage images in a 64 MiB JSON body, with a 16 MiB limit per image or UTF-8 HTML document and a 32-million-pixel limit per image. Invalid inputs return `400`; stale image references or a mismatch with the current screenshot setting return `409`.

## Bare URL capture

Send `{ "url": "https://example.org/article" }` to `/api/ingest/url` through the same opt-in Development listener, or to `/api/library/save/url` from the owner's browser session as described in [direct save](#owner-settings-and-direct-save). The submitted URL, without its fragment, identifies the Vault item. Redirects do not change that identity. Relative links to archive dependencies are resolved against the final document or stylesheet URL.

Set `Renderer__BaseUrl` to the private origin of the [optional Playwright sidecar](../renderer/README.md) to try a rendered DOM first, even for HTML-only saves. If the renderer is absent or unavailable and no screenshot is missing, the backend extracts a reader view with SmartReader and builds the archive with AngleSharp. Both paths use the same archiver, which can inline stylesheets, raster images and font assets. It omits blocked or unavailable dependencies, CSS imports, alternate image sources, media and active page content. Captures are anonymous, so pages that need sign-in may not render correctly. Archives are untrusted and require a signed URL to view.

A new screenshot is required when visuals are enabled or when a promotion-time request still calls for one. An already stored, verified screenshot meets that requirement. If the screenshot cannot be rendered, the route returns `503` without saving partial output or dropping the promotion request. A later recapture can fulfill the request even if the setting is now off; requests are not dispatched automatically. A destination blocked by URL policy returns `400`, not a fallback render attempt. Origin fetch or extraction failures return `502`. Busy or timed-out captures return `503`.

Outbound fetches use public HTTP(S) destinations on default ports only. Every connection pins an address from a checked DNS answer, and redirects are checked independently. There are no owner cookies, credentials, proxies, or referrer headers. The backend accepts a 32 KiB URL request body and allows two concurrent URL captures with a 28-second deadline. It follows up to four redirects per fetch, reads up to 1 MiB of HTML, and spends at most four seconds fetching up to 24 archive dependencies (512 KiB per dependency). Archive output is also bounded by the existing snapshot limit. Keep internal services on private networks; use an egress firewall for any sensitive destinations reachable via public addresses.

## Local curation API

Use the same Development flag and direct loopback listener as for capture. The routes below are not mapped in Production; the signed-in owner uses the [owner curation routes](#owner-curation) for promotion, favorites, notes, tags, and collections. Notes and collections have no Development routes.

| Method and route                               | Request                            | Success                                                                                             |
| ---------------------------------------------- | ---------------------------------- | --------------------------------------------------------------------------------------------------- |
| `GET /api/items/{id}/curation`                 | None                               | Item `id`, `tier`, `expiresAt`, `isFavorite`, `tags` (`id`, `name`, `source`), and `collectionIds`. |
| `PUT /api/items/{id}/promote`                  | None                               | `204`; keeps the original item ID and clears expiry.                                                |
| `PUT /api/items/{id}/favorite`                 | `{"isFavorite": true}` or `false`. | `204`; protects an item from TTL without changing its tier or expiry.                               |
| `POST /api/items/{id}/tags/manual`             | `{"name": "..."}`                  | `204`; adds a manual assignment.                                                                    |
| `PUT /api/items/{id}/tags/ai/{tagId}/accept`   | None                               | `204`; converts an AI assignment to manual.                                                         |
| `DELETE /api/items/{id}/tags/{source}/{tagId}` | `source` is `manual` or `ai`.      | `204`; removes only that assignment.                                                                |

Missing items or tags to accept return `404`. Names are trimmed and limited to 256 characters. Adding a manual tag with the same name as an AI tag leaves the two assignments distinct until the AI tag is accepted or removed. Removing a favorite from an already expired Stream capture makes it eligible for the next sweep.

Standalone promotion stores a `vault_snapshot_requests` row for any missing webpage outputs: HTML by default and a screenshot if enabled at promotion. A later Vault capture, including a bare URL recapture, removes the request once all requested outputs are stored.

## Search, previews, and live events

These routes require an active owner session cookie on `OwnerAuth__Origin` over HTTPS, with the same trusted proxy rules as browser login. A device token cannot read them. For a browser GET, `Origin` can be absent; if present, it must match the configured origin. Responses are not cached.

`GET /api/search?q=...` accepts one non-blank, URL-encoded query of up to 512 characters. It returns up to 50 results with `id`, `kind`, `tier`, `title`, `canonicalUrl`, and `domain`. Hybrid search is the default. It combines PostgreSQL `ts_rank_cd` keyword ranks, local SigLIP cosine ranks, and optional deep text embedding ranks. Each signal contributes at most 50 distinct items, using the nearest asset or chunk for each item's semantic rank. Reciprocal Rank Fusion adds `1 / (60 + rank)` for each signal that returned the item, with ranks starting at one. `HybridSearch__VaultBoost` multiplies a Vault item's fused score (default `1.2`, allowed `1` to `2`).

In `Owner` mode, use the search query toggle in `/settings` to control whether web and Telegram searches send text to the embedding provider. Turning it off keeps Vault indexing active. In `Deployment` mode, set `HybridSearch__AllowExternalQueryEmbeddings=true` to allow query sharing (default `false`). Both modes send queries only when the active provider has compatible indexed chunks. Model ID and dimension must match; a response from a query overtaken by a model switch or rebuild is discarded. Existing vectors in the same embedding space remain searchable during rebuilds.

Either semantic signal can be missing without disabling the others. Both have a 500 ms budget per search. Local query encoding skips a busy inference slot instead of waiting for indexing. The hybrid path computes exact cosine ranks at the item level so many assets or chunks on one item cannot fill the candidate list. This scans compatible vectors and can miss the search deadline as the library grows. The separate asset-level lookup still uses pgvector's HNSW index.

Use `&mode=keyword` to skip models, provider requests, and Vault boosting and keep the original keyword response. Keyword search can find committed capture metadata before enrichment runs. It matches titles, URLs (including path keywords), domains, readable text, notes, tags, OCR, and vision descriptions. PostgreSQL web search syntax applies separately to item text, each tag, and each image. In keyword mode, queries without an indexable term return no results.

Hybrid results also include `sourcePageId`, `sourcePageUrl`, and `preview`, each nullable. A standalone image keeps its captured source URL even if the page is not in the library. For a webpage hit with a preview, the source is that page itself. An image whose OCR text or caption matched the keyword query takes precedence over a visual match. A preview contains `assetId`, `width`, and `height` in original pixels, and `hasThumbnail`. Use `GET /api/media/{assetId}/thumbnail` for the verified WebP (up to 1 MiB) when `hasThumbnail` is true. This route never serves originals; a missing or corrupt thumbnail returns `404`.

### Image search

`GET /api/items/{id}/similar` uses the item's primary image. Set `assetId` to the UUID of a linked image to search from that image instead, such as an embedded image in a webpage hit. The route returns `404` if the item or requested image is missing or if no primary image is set and no `assetId` is supplied. The query item is excluded from the results. Other items that share its image can still match.

`POST /api/search/image` accepts one raw JPEG, PNG, WebP, or GIF, such as a pasted browser `File` or `Blob`. Set `Content-Type` to match the bytes and send the exact configured `Origin` header. The route rejects multipart, JSON, URLs, and `Content-Encoding`. It reads the first, orientation-corrected frame and accepts at most 8 MiB, 8 million pixels, and 8192 pixels per edge. Invalid or oversized images return `400` or `413`; an unsupported media type returns `415`. Each API process admits one upload search at a time; overlapping uploads return `429` with `Retry-After`. Both routes share the workspace's five-second deadline. The server keeps the upload and its features in memory without sending them to an inference provider, storing them, or queueing a job. Keep request bodies out of proxy logs.

Both routes accept one `tier` (`All`, `Vault`, `Stream`, or `Favorites`) and one `media` (`Everything`, `Webpages`, or `Images`). The defaults are `All` and `Everything`. Results are limited to 50 captures and use the same preview and source fields as hybrid search. Each item appears once with its best matching image. The additional fields are `matchKind`, `hammingDistance`, and `cosineSimilarity`; a measurement is `null` if either image lacks that signal.

`Exact` means the stored SHA-256 matches. `NearDuplicate` means the 64-bit perceptual hash differs by at most eight bits. These groups come first, ordered by Hamming distance and then cosine similarity where available. `Visual` matches follow in descending cosine similarity, with a minimum similarity of `0.5`. Ties use stable IDs. For an upload, unavailable or busy local inference (or an encoding deadline of two seconds) leaves just exact and near-duplicate matching. A stored query can still use an already indexed embedding without loading models.

The duplicate path checks library hashes independently of vector indexing. The visual path uses the existing pgvector cosine HNSW index and considers up to 200 candidate assets before choosing the best match per item. On a small library PostgreSQL can use a scan instead. Restrictive filters or many images on the same item can leave fewer visual hits than an exhaustive search, even if more qualifying images are present. The hash scan may take longer on a large library; a search that exceeds its deadline returns `503`.

### Library browsing

`GET /api/library/items` lists captures newest first, ordered by capture time and then by ID, both descending. It accepts the same `tier` and `media` values as image search, plus at most one `collection` or `tag` UUID. An unknown collection or tag returns an empty page. `limit` sets the page size, from 1 to 60 (default 40). Pass `nextCursor` from the previous response as `cursor` to read the next page; a `null` cursor means the last page. The cursor is the position after the last item returned, so captures added later do not shift or repeat later pages. Invalid or repeated values return `400`.

Each item has `id`, `kind`, `tier`, `title`, `canonicalUrl`, `domain`, `capturedAt`, `expiresAt` (`null` for Vault), `isFavorite`, `excerpt`, and `preview`. The excerpt is plain text of at most 280 characters, taken from the start of the readable Markdown with images and formatting removed, or `null`. Clients must still render it as text. `preview` describes the primary image in the same shape as search results, or is `null`.

`GET /api/library/items/{id}` returns one capture, or `404` if it does not exist. It has every listed field plus `notes` (the owner's plain text, or `null`), `readableMarkdown` (the full extracted Markdown, or `null`), `hasHtmlSnapshot`, `hasVisualSnapshot`, `tags`, and `collections`. Each tag assignment has `id`, `name`, and `source` (`manual` or `ai`), ordered by name and then source. A tag the owner and the AI both assigned appears twice. Each collection the item belongs to has `id` and `name`, ordered by name. Markdown comes from captured pages, so render it as untrusted text without raw HTML. The web workspace opens this route for its item view, including from a search hit's source page.

`GET /api/library/items/{id}/screenshot` returns the stored full-page screenshot of a Vault webpage as `image/png` or `image/webp`, up to 16 MiB. The server verifies the blob digest and the PNG or WebP signature before sending any bytes; a missing, corrupt or other blob returns `404`. Like thumbnails, it uses the session cookie and sends `Cross-Origin-Resource-Policy: same-origin`, `nosniff`, `no-referrer`, and a sandbox CSP. To view the archived HTML, use a signed snapshot link in an iframe with an empty `sandbox` attribute, as described in [Signed snapshot and media links](#signed-snapshot-and-media-links).

`GET /api/library/facets` returns `collections` and `tags`, each with `id`, `name`, and `itemCount`. Collections appear by name, up to 200, including empty ones. `GET /api/library/collections` returns the same list on its own. For more collections, request `?offset=200`, `?offset=400`, and so on until a page has fewer than 200 rows. Names sort first, then IDs. Negative or repeated offsets return `400`. Tags appear by item count and then name, up to 100, and only while at least one item has them. A tag counts each item once, whether the owner or AI added it.

### Owner curation

These routes use the same session and transport rules and require the exact configured `Origin` header. Each returns `204` on success (`201` when creating a collection) and `404` for a missing item, collection, or tag to accept. Bodies are limited to 8 KiB, except for notes (64 KiB).

| Method and route                                       | Request                                      | Effect                                                                     |
| ------------------------------------------------------ | -------------------------------------------- | -------------------------------------------------------------------------- |
| `PUT /api/library/items/{id}/promote`                  | None                                         | Moves a Stream item to Vault, keeping its ID and clearing its expiry.      |
| `PUT /api/library/items/{id}/favorite`                 | JSON `{"isFavorite": true}` or `false`       | Sets or removes expiry protection without changing tier or expiry date.    |
| `PUT /api/library/items/{id}/notes`                    | JSON `{"notes": "..."}`                      | Replaces notes (up to 10,000 characters after trimming). Blank clears them. |
| `POST /api/library/items/{id}/tags/manual`             | JSON `{"name": "..."}`                       | Adds a manual assignment. An AI assignment of the same name stays apart.   |
| `PUT /api/library/items/{id}/tags/ai/{tagId}/accept`   | None                                         | Converts the AI assignment to a manual one.                                |
| `DELETE /api/library/items/{id}/tags/{source}/{tagId}` | `source` is `manual` or `ai`.                | Removes only the assignment with that provenance.                          |
| `POST /api/library/collections`                        | JSON `{"name": "..."}`                       | Creates an empty collection and returns its `id`, `name`, and `itemCount`. |
| `PUT /api/library/collections/{collectionId}`          | JSON `{"name": "..."}`                       | Renames the collection.                                                    |
| `DELETE /api/library/collections/{collectionId}`       | None                                         | Deletes the collection and its memberships. The items stay in the library. |
| `POST /api/library/items/{id}/collections`             | JSON `{"addTo": [...], "removeFrom": [...]}` | Adds the item to the `addTo` collections and removes it from `removeFrom`. |

Promotion and tags behave as in the [local curation API](#local-curation-api), including the snapshot request recorded at promotion. Names are trimmed and limited to 256 characters; two collections may share a name. Invalid names, sources, or JSON return `400`; a non-JSON body returns `415`.

A membership change names 1 to 100 collection UUIDs across `addTo` and `removeFrom`, with no UUID in both lists; either list may be omitted. It runs in one transaction under the item's write lock. Only `collection_items` rows change, so an item in several collections is still one item with one set of assets and blobs. If the item or any collection in `addTo` is missing, the route returns `404` and changes nothing. Adding an existing membership or removing an absent one does nothing. Collection membership does not protect a Stream item from expiry, and these changes do not send live events.

### Owner settings and direct save

These routes use the same session and transport rules as the workspace routes. Writes require the exact configured `Origin` header. Responses are not cached, and the API does not log these requests.

| Method and route               | Request                                                     | Success                                           |
| ------------------------------ | ----------------------------------------------------------- | ------------------------------------------------- |
| `GET /api/settings`            | None                                                        | `streamTtlDays` and `visualSnapshotsEnabled`.     |
| `PUT /api/settings`            | JSON with both `streamTtlDays` and `visualSnapshotsEnabled` | `200` with the stored values.                     |
| `POST /api/library/save/url`   | JSON `{"url": "..."}`, up to 32 KiB                         | `id`, `tier` (`Vault`), and `expiresAt` (`null`). |
| `POST /api/library/save/image` | One raw JPEG, PNG, WebP, or GIF, up to 16 MiB               | Same as URL save.                                 |

`streamTtlDays` is an integer from 1 to 3650 and `visualSnapshotsEnabled` a boolean. Anything else returns `400` and changes nothing. A new retention applies to Stream captures and recaptures made after the change; expiry times already set on stored items stay as they are. With visual snapshots on, every later Vault webpage save needs a screenshot: the extension must send one, and a URL save needs the renderer sidecar.

A URL save runs [bare URL capture](#bare-url-capture) on the server with the same public-destination policy, limits, and status codes: `400` for a blocked or invalid URL, checked before any request; `502` for origin failures; and `503` when capture is busy, times out, or cannot produce a required screenshot. The browser never fetches the page. An image save reads the raw body as [image search](#image-search) does. `Content-Type` must be one of the four image types, with no `Content-Encoding`, or the route returns `415`. Bytes in a different format return `400`. The image goes to Vault without a URL or title through the normal capture pipeline. Each process accepts two image saves at a time; a third returns `429` with `Retry-After`.

Both save routes check the session within the shared workspace limits, then run outside them with a 30-second deadline, so a slow fetch or upload does not hold up other owner requests. Keep request bodies of these routes out of proxy logs.

### Live events

`GET /api/events/stream` opens a `text/event-stream` response. `item-captured`, `item-promoted`, and `deep-enrichment-completed` send only `{"itemId":"<uuid>"}`. `local-enrichment-completed` sends only `{"assetId":"<uuid>"}`. The server emits changes after the corresponding transaction commits.

The stream sends a keepalive comment after 15 seconds of inactivity and checks that the session is still active before every frame. Each process accepts 16 streams; excess requests receive `429` with `Retry-After`. A stream closes after at most 15 minutes, sooner if the session ends or a write stalls. Configure the reverse proxy to flush events without buffering, with an idle timeout longer than the keepalive interval. Use events as refresh notices: delivery is local to the API process, lagging subscribers can lose old notices, and reconnects do not replay missed events. Avoid logging session cookies, event bodies, or search query strings at the proxy.

## Enrichment queue

Ingestion commits the capture metadata, generated search vectors, and pending jobs together. It queues one Local job per shared image asset and one Deep job per Vault item on capture or promotion. A Vault webpage resave that changes Markdown or the primary image invalidates any Deep lease, removes outdated text embeddings, and requeues the same job. Capturing an item or asset again also gives its failed jobs a new retry budget. A passive resave of a Vault webpage can add embedded images but cannot replace its Markdown or set a new primary image. The migrations also queue work for existing assets and Vault items. Webpage snapshot requests continue to be fulfilled by a later Vault capture, not by an enrichment job.

Each registered pass has a bounded channel of job IDs and one worker per API process. Workers poll PostgreSQL; an ID in memory does not reserve a job. The worker claims it in PostgreSQL before running the pass. A claim abandoned by a crash or shutdown can be reclaimed after its 90-second lease expires. Observed failures retry after five seconds, stopping if the failed attempt was the third or later claim. An expired claim itself does not prevent recovery, even if it was the last scheduled retry.

The Local handler runs when the blob root and supported model files are available. Deep jobs remain unclaimed without an active provider. An attempt has a 60-second deadline. Both passes prepare output before the worker opens the completion transaction, and the worker commits it with the completion record only if the claim still owns the lease. Deep writes also require the active generation. A handler can run again after a crash.

## Deep Enrichment

New installations use `Owner` mode. Open [Settings](#owner-managed-providers) to add an OpenAI-compatible vision or embedding provider. Deep Enrichment stays off until you add one.

Only Vault items are eligible. Vision sends the primary image as a metadata-free JPEG (first frame, at most 1,024 pixels per edge and 2 MiB). Embeddings send readable Markdown and any saved primary-image description. Capture URLs, HTML snapshots, screenshots, embedded image bytes, and owner notes are omitted from provider requests. Markdown and images can themselves contain private data. Set providers only when you want to share those inputs with them; when the providers differ, the embedding provider also receives the vision model's description.

To manage providers through deployment settings instead, configure the variables below. Setting `DeepEnrichment__Revision` or any provider setting in the table makes Settings read-only. Invalid deployment settings leave enrichment unavailable.

| Setting                                                                                     | Value                                                                                                                                                                          |
| ------------------------------------------------------------------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| `DeepEnrichment__Revision`                                                                  | Positive deployment revision. Set the same revision and provider settings on every replica.                                                                                    |
| `DeepEnrichment__Vision__BaseUrl` / `DeepEnrichment__Embeddings__BaseUrl`                   | Provider API base URL, including an API prefix such as `/v1`. The server appends `chat/completions` or `embeddings`. Omit the provider's settings to leave that operation off. |
| `DeepEnrichment__Vision__Model` / `DeepEnrichment__Embeddings__Model`                       | Exact model name expected by that provider.                                                                                                                                    |
| `DeepEnrichment__Vision__ApiKey` / `DeepEnrichment__Embeddings__ApiKey`                     | Optional bearer token. Inject through your deployment's secret manager.                                                                                                  |
| `DeepEnrichment__Embeddings__Dimensions`                                                    | Expected dimension, from 1 to 4,096. A mismatched result fails the whole attempt.                                                                                              |
| `DeepEnrichment__Embeddings__SendDimensions`                                                | Default `false`. Set to `true` only for providers that accept a `dimensions` field in the request.                                                                             |

Vision uses non-streaming chat completions with inline images and `max_tokens`. Embeddings use JSON batches with `encoding_format` set to `float`. Both modes accept `http://` and `https://` endpoints on public or private networks, with or without bearer keys. Use HTTPS whenever possible. Plain HTTP exposes keys and request contents to anyone who can monitor the connection. Omit credentials, query strings, and fragments from provider URLs. The client uses fixed routes, ignores redirects, and sends no proxy credentials or cookies. Keep keys and model request bodies out of logs. Invalid settings leave Deep Enrichment disabled on that process. Vision also needs `Ingestion__BlobRoot`. FTS and Local run independently of any Deep provider.

When changing an endpoint, model, or embedding dimension, increase the revision and restart all replicas with the same configuration. The first process at the newer revision activates it and schedules old Vault jobs for background processing. An older revision or a conflicting configuration at the active revision cannot run Deep jobs or replace active settings. Use a higher revision even when rolling back to earlier provider settings. Rotating only a key leaves the index unchanged without re-indexing. To turn off all providers across replicas, remove their settings and deploy a higher revision. Stop old instances if you must interrupt requests already sent to the previous provider.

The embedding `model_id` identifies the canonical endpoint, wire model name, and expected dimension while excluding credentials and differing from the wire model string. A rebuild reuses a stored description for the same vision model and image and leaves tags the owner removed or accepted untouched. Each item sends at most 16 Markdown chunks and six description chunks, up to 2,000 UTF-8 bytes per chunk. Searchable Markdown remains intact; content beyond the deep chunk limit has no embedding. The client allows up to 24 seconds per call, 32 KiB for a vision response, and 2 MiB for an embedding response. The queue handles retries.

Send `POST /api/auth/deep-enrichment/rebuild` with no body, a live owner session cookie, and the exact configured `Origin` over HTTPS. The action returns `202` and schedules a rebuild for the newest active embedding model. Requests within one minute of an accepted rebuild reuse the active rebuild window. An inactive embedding provider or stale replica returns `503`. Existing vectors are replaced per item after a successful attempt; rows for a previous model or dimension remain outside the active embedding space. Keywords, captions, and local visual vectors remain available during rebuilding.

### Owner-managed providers

In `/settings`, enter the API base URL and model for each provider you want to use. Include the API prefix (for example, `/v1`) and omit the operation path. No endpoint allowlist or HTTP opt-in is required; the server ignores `AllowedBaseUrls` and `AllowPrivateHttp` if set.

ASP.NET Core Data Protection encrypts each API key for its operation and canonical base URL before Violet stores it in PostgreSQL. By default, the key ring lives under `ASP.NET/DataProtection-Keys` in the API user's local application data directory. On Unix, if that directory is undefined, Violet uses `$HOME/.aspnet/DataProtection-Keys`.

To choose a different location, set `DeepEnrichment__OwnerSettings__KeyDirectory` to an absolute path. Violet creates the directory if permissions allow. Use persistent storage shared by all replicas, restrict access to the API identity and trusted operators, and back up the key ring separately from PostgreSQL. Without a writable key ring, you can still configure providers that need no key.

| Method and route                         | Request                                                                      | Success                           |
| ---------------------------------------- | ---------------------------------------------------------------------------- | --------------------------------- |
| `GET /api/auth/deep-enrichment/settings` | Session cookie                                                               | `200` with the settings view.     |
| `PUT /api/auth/deep-enrichment/settings` | Session cookie, exact `Origin`, JSON `vision`, `embeddings` and optional `sendsSearchQueries`, up to 16 KiB | `200` with the new settings view. |

The view has `management` (`Deployment`, `Owner`, or `Unavailable`), `status` (`Off`, `Active`, `Inactive`, or `Blocked`), `revision`, `lastRebuildAt`, `canStoreApiKeys`, `vision`, `embeddings`, and `sendsSearchQueries`. Each provider is `null` or has `baseUrl`, `model`, `dimensions`, `sendDimensions`, and `hasApiKey`. `sendsSearchQueries` reports the saved owner preference or, in `Deployment` mode, `HybridSearch__AllowExternalQueryEmbeddings`. Deployment-managed providers appear read-only with `baseUrl` shortened to the provider origin (omitting URL path segments), and `PUT` returns `409` for them. Keys are never returned, and the API does not log these routes.

A `PUT` replaces both choices. Omit a provider or send `null` to turn it off. Each provider needs `baseUrl`, `model`, and `apiKeyAction`; embeddings also need `dimensions` (1 to 4,096) and accept `sendDimensions`. `apiKeyAction` is `keep`, `replace` with `apiKey`, or `clear`. `keep` reuses the stored key only for the same base URL. With a changed endpoint it returns `400`, so enter the key again or clear it. `replace` without key storage returns `409`. Problem details never repeat submitted values.

With embeddings enabled, `PUT` defaults `sendsSearchQueries` to `true` if you omit it. Send `false` to keep search terms local. Without an embedding provider the flag is always `false`.

Each save takes a revision higher than any deployment or earlier save and activates it in the same transaction, as a new deployment revision would. A changed endpoint, model, dimension or dimension flag schedules Vault items for re-indexing; changing only a key or `sendsSearchQueries` leaves the index generation and existing Vault vectors unchanged. Other replicas load the new settings within about a second. A replica still holding older settings, or one started with an older deployment revision, cannot claim Deep jobs, commit output, send search queries or schedule a rebuild. If the current key ring cannot decrypt a stored API key, the status is `Blocked` and that process sends no provider requests until the owner saves again. A deployment-managed process started with a higher revision takes over, and owner-managed processes report `Inactive` until the owner saves again.

## Local CPU inference

Set `LocalEnrichment__ModelDirectory` to an absolute path on a trusted, read-only filesystem containing the five files below. Also configure `Ingestion__BlobRoot`. At startup the worker verifies each model file by SHA-256 and opens the ONNX sessions before claiming jobs. Without this setting or with an incomplete or incompatible directory, Local jobs remain pending and keyword search still works. Restart after adding or fixing the files. The API never downloads models or calls an external service for local inference.

RapidOCR reads the first, orientation-corrected frame of each verified original and stores text on the shared asset. It recognizes Chinese and English text, works best on upright text, and does not run an orientation classifier. To bound CPU work, it uses an image edge of at most 1,280 pixels and processes at most 48 detected text regions per image. Indexing and query encoding share one inference slot per API process, with at most two ONNX threads per run.

SigLIP stores each 768-dimensional image embedding in `assets.local_siglip_vec`. Text queries use the paired text encoder in the same space. `LocalVisualSearch.FindAsync` orders assets by cosine distance using the pgvector HNSW index; the hybrid route ranks items by their closest linked asset.

### Prepare the model files for a disposable test

The test uses two Apache-2.0 model sources:

- [RapidOCR ONNX Runtime 1.4.4](https://pypi.org/project/rapidocr-onnxruntime/1.4.4/) provides the Chinese/English PP-OCRv4 detector and recognizer. The setup script dynamically quantizes their convolution and matrix weights to 8-bit for ONNX CPU. The recognizer carries its own matching character dictionary.
- [ONNX Community SigLIP base patch16-224](https://huggingface.co/onnx-community/siglip-base-patch16-224-ONNX/tree/9f0328bdd0eb4f62d0f6c10625f43d882b32102b) provides the paired INT8 graph. The script extracts its image and text embeddings into separate graphs without requantizing. `tokenizer.json` comes from the [matching Google checkpoint](https://huggingface.co/google/siglip-base-patch16-224/tree/7fd15f0689c79d79e38b1c2e2e2370a7bf2761ed).

Start in `src/backend` with a disposable Python 3.13 environment and a fresh `WORK` directory outside the repository. Downloads and Python are only needed to prepare the files.

```sh
python -m pip install onnx==1.20.1 onnxruntime==1.24.4 protobuf==7.36.2
python -m pip download --no-deps --only-binary=:all: --python-version 3.12 rapidocr-onnxruntime==1.4.4 -d "$WORK"
curl -fL 'https://huggingface.co/onnx-community/siglip-base-patch16-224-ONNX/resolve/9f0328bdd0eb4f62d0f6c10625f43d882b32102b/onnx/model_int8.onnx?download=true' -o "$WORK/siglip-paired-int8.onnx"
curl -fL 'https://huggingface.co/google/siglip-base-patch16-224/resolve/7fd15f0689c79d79e38b1c2e2e2370a7bf2761ed/tokenizer.json' -o "$WORK/tokenizer.json"
python Violet.Tests/Fixtures/LocalEnrichment/prepare_models.py "$WORK" "$WORK/models"
```

The script verifies the three downloads before opening the graphs and writes the following files (about 207 MiB total):

| File                      | SHA-256                                                            |
| ------------------------- | ------------------------------------------------------------------ |
| `rapidocr-det-int8.onnx`  | `3b6b25a39dce1b52e1bbc42d0bf1f21b26c4d0a30e0c64f9f23835536002908a` |
| `rapidocr-rec-int8.onnx`  | `f54c98fab990df42384670c8e3eef1750021245d14982658dfc79673a00d2d19` |
| `siglip-vision-int8.onnx` | `9c092661d657706fc8f7188756072886c3fff3f0bab64ac47bda16d8010b2202` |
| `siglip-text-int8.onnx`   | `6d2e552ba8e6c45223799df157eaff90476a67b52b3bd4e2cdd916f0b7d7a6dc` |
| `tokenizer.json`          | `c6e405cb7c670d56636a9402c81023a55bc6c3c53d89cf02b92f5c5005bfe920` |

Set `VIOLET_TEST_POSTGRES` as in [Apply migrations](#apply-migrations) and `VIOLET_TEST_LOCAL_MODELS` to the absolute path of the new model directory. Run `dotnet test --configuration Debug --filter 'FullyQualifiedName~LocalEnrichmentTests|FullyQualifiedName~HybridSearchTests|FullyQualifiedName~ImageSearchTests'`. The tests use fixture images to check OCR keyword recall, natural-language visual ranking, hybrid fusion, and exact and recompressed image matches ahead of broader visual matches. Provider calls in hybrid tests go only to a disposable loopback mock. The real inference cases skip if `VIOLET_TEST_LOCAL_MODELS` is unset. No model weights are stored in the repository.

## Stream retention

The worker runs when the database and absolute blob root are configured. Set `Retention__Enabled=false` to suspend it. It starts a sweep at startup and processes up to 32 expired, non-favorite Stream items per transaction. It waits one minute between sweeps, or one second after a full batch. It skips locked items and retries failed sweeps on the next pass. Shared assets stay in place while any item references them through `primary_asset_id` or `item_assets`. Capture locks existing items before taking blob locks so a concurrent sweep cannot delete an item that capture is refreshing or promoting.

## Blob storage contract

Use the same trusted blob directory (normally `/data/blobs`) for every process sharing the database. Keep the directory and its shards on one filesystem. `ContentAddressedBlobStore` writes originals, WebP previews, and visual snapshots at `<first two hex>/<next two hex>/<sha256>`. HTML snapshots use the `.html.zst` suffix; their SHA-256 identifies the HTML before compression. Writes publish only complete files and leave an existing file in place after verifying it. Reads verify the decoded bytes; discard the destination if verification fails.

To add or change a database reference, start an explicit `READ COMMITTED` transaction and call `BlobReferenceStore.LockReferencesAsync` once with all digests the operation will attach. Under those locks, write blobs with the expected digests or verify the existing files in the encoding each role needs, then save and commit the metadata. The PostgreSQL locks last until the transaction ends, including when another process does the cleanup. SQL writers that bypass this contract can create references to missing files.

Commit reference removals before passing candidate digests to `DeleteIfUnreferencedAsync`. Cleanup takes the same lock in its own transaction and keeps the files if any asset row names the digest as its original or thumbnail, or if any item row names it in either snapshot column. An asset row keeps its files even without an item link. The retention worker removes asset rows only if its batch removed their last item link, then checks all asset and snapshot references before deleting files. It retries file cleanup once and logs the digest on failure. A crash after the metadata commit, a persistent cleanup failure, or a rolled-back file publication can leave unreferenced files. Sweeps do not scan for unrelated orphan files.
