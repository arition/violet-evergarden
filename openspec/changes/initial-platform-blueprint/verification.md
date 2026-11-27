# Verification: initial-platform-blueprint (task 8.2)

## Stack run

`pnpm --filter web test:e2e:stack` runs `src/web/e2e-stack/stack/run.ts test`. That script builds the Chrome and Edge extensions, builds the app and renderer images, starts the Compose project `violet-e2e`, and runs the migration job. It then runs `src/web/playwright.stack.config.ts` and removes every container, volume, and generated secret, even when tests fail. The stack consists of:

- `deploy/docker-compose.yml` and `deploy/docker-compose.renderer.yml`: the production images for the API with the built SPA and the ONNX models, plus PostgreSQL 17 with pgvector and the Chromium renderer.
- `src/web/e2e-stack/stack/compose.e2e.yml`: a test-only overlay. Kestrel serves HTTPS with a certificate generated for each run. The Telegram worker polls a fake Bot API (`TelegramBot__ApiBaseUrl`), and the only allowed AI provider endpoint is an OpenAI-compatible stand-in (`src/web/e2e-stack/stack/fakeServices.ts`).

The browser uses no API mocks. The setup project creates the owner and chooses the AI providers in Settings. The `stack` project then runs every other test against the shared library. The `final` project switches the embedding model and changes how the owner signs in, so it runs last. The extension tests install the built Chrome MV3 package in Chromium. They map public-looking host names to a loopback fixture site because passive capture never observes `localhost`.

The suite ran on Windows 11 with Podman 5 (`VIOLET_E2E_COMPOSE="podman compose"`, using a Docker Compose v5.8.0 provider):

```text
pnpm --filter web test:e2e:stack
28 passed (setup 2, stack 21, final 5), 0 failed, 0 skipped
```

## Scenario coverage

Test file paths are relative to `src/web/e2e-stack/`.

### owner-auth

| Scenario | Tests | Result |
| --- | --- | --- |
| First-run owner setup succeeds | `owner-bootstrap.setup.ts` › first-run setup creates the owner once and signs them in | Pass |
| Repeated setup attempt is rejected | `owner-bootstrap.setup.ts` › first-run setup creates the owner once and signs them in (403 with the correct token, old password still works, new one does not) | Pass |
| Passkey login succeeds | `owner-sign-in.final.ts` › a registered passkey signs in without a password or TOTP code (real WebAuthn registration and assertion with a Chromium virtual authenticator) | Pass |
| Password login with TOTP enabled | `owner-sign-in.final.ts` › with TOTP on, a correct password alone does not sign in until a valid code follows | Pass |
| Brute-force login attempts are throttled | `owner-sign-in.final.ts` › repeated failed sign-ins from one address are throttled with Retry-After | Pass |
| Authenticated session cookie authorizes API and image requests | `owner-bootstrap.setup.ts` (HttpOnly, Secure, SameSite=Lax cookie; session check 204); `search.stack.ts` › tier filters and both layouts show only the chosen tier with session-loaded thumbnails (thumbnail loads with the cookie, 401 without) | Pass |
| Expired or revoked session is rejected | `owner-sign-in.final.ts` › signing out revokes the session cookie, which the server then rejects and clears (401 and an expired `Set-Cookie`) | Pass (logged-out case). A session reaching its natural expiry is not waited for on the stack; `Violet.Tests/OwnerPasswordEndpointsTests.cs` › `BootstrapAndPasswordSessionsExpireAndCanBeRevokedIndependently` covers it with a fake clock. |
| Interactive extension pairing approval | `extension-capture.stack.ts` › pairs through the owner approval page and keeps its token in extension storage | Pass |
| Revoked device token is denied immediately | `extension-capture.stack.ts` › revoking the device in Settings blocks only its token | Pass |
| Sandboxed HTML snapshot loads via valid signed URL | `vault-snapshots.stack.ts` › a default save keeps reader text and an HTML archive shown in an empty sandbox | Pass |
| Expired or tampered signed URL is rejected | `vault-snapshots.stack.ts` › a default save keeps reader text … (tampered signature, expired link, wrong resource kind, moved item ID all 401) | Pass |
| Authorized owner interacts with Telegram bot | `telegram.stack.ts` › all three tests | Pass |
| Unauthorized Telegram user messages the bot | `telegram.stack.ts` › ignores other users and serves only the configured owner | Pass |

### browser-extension

| Scenario | Tests | Result |
| --- | --- | --- |
| Extension pairs and authenticates across supported browsers | `extension-capture.stack.ts` (Chrome build, full suite); `extension-edge.stack.ts` › the Edge build pairs and authenticates preflight and capture with its stored token | Pass for the Chrome and Edge builds in Playwright's Chromium. Firefox was not run; see below. |
| Incognito or blocklisted page is never passively captured | `extension-capture.stack.ts` › honors Pages Only and Block Domain rules and drops a quick bounce (Block Domain rule and the built-in sign-in pattern `accounts.*`) | Pass for blocklists. Incognito was not run; see below. |
| Per-domain Pages Only rule suppresses passive image sweeping | `extension-capture.stack.ts` › honors Pages Only and Block Domain rules … | Pass |
| Qualifying article read triggers passive Stream capture | `extension-capture.stack.ts` › captures a page read for ten seconds and its large image into Stream | Pass |
| Quick tab bounce below dwell threshold is ignored | `extension-capture.stack.ts` › honors Pages Only and Block Domain rules and drops a quick bounce | Pass |
| Hotlink-protected image scrolled in viewport is captured intact | `extension-capture.stack.ts` › captures a page read for ten seconds … (the fixture image requires the page's cookie and Referer; a direct fetch gets 403; uploaded bytes equal the original); › skips re-uploading an image the server already stores (preflight dedup) | Pass |
| One-click extension popup saves webpage with HTML snapshot to Vault | `extension-capture.stack.ts` › Save to Vault in the popup archives a page on a blocked domain | Pass. The background opens the real `popup.html` in an inactive tab because Playwright cannot click the toolbar button. |
| Right-clicking an image saves it to Vault with page context | `capture-lifecycle.stack.ts` › explicitly saving a URL or image already in Stream upgrades the same item to Vault (the menu's `/api/ingest/image` Vault contract with image URL and page URL) | Not run in the browser; see below. Server contract: pass. |
| Captures made while NAS is unreachable sync upon reconnection | `extension-capture.stack.ts` › keeps passive captures in the outbox while the server is unreachable and sends them in order | Pass |

### capture-lifecycle

| Scenario | Tests | Result |
| --- | --- | --- |
| Webpage item links extracted image assets | `search.stack.ts` › text search ranks uncaptioned images … (the page matches its photo exactly); `capture-lifecycle.stack.ts` › the reaper … (the page is returned for its photo before reaping) | Pass |
| Standalone viewport or uploaded image retains source context | `extension-capture.stack.ts` › captures a page read … (`sourcePageUrl`); `search.stack.ts` › text search ranks … (image hit carries `sourcePageId`) | Pass |
| Expired Stream item is reaped while shared Vault assets remain intact | `capture-lifecycle.stack.ts` › the reaper deletes expired Stream items and unshared blobs but keeps assets Vault still uses | Pass. The test moves `captured_at` and `expires_at` into the past with SQL to stand in for the TTL. The real reaper worker then removes the items and the blob. |
| Promoting or explicitly re-saving a Stream item upgrades it to Vault | `extension-capture.stack.ts` › promotes Stream captures in the workspace and accepts an AI tag; `capture-lifecycle.stack.ts` › explicitly saving a URL or image already in Stream upgrades the same item to Vault | Pass |
| Preflight check prevents redundant blob upload | `extension-capture.stack.ts` › skips re-uploading an image the server already stores | Pass |
| Thumbnail derivatives are generated on image ingestion | `search.stack.ts` › tier filters … (thumbnails load); `capture-lifecycle.stack.ts` › the reaper … (preview dimensions and thumbnail routes); exact and near-duplicate image search relies on the stored SHA-256 and pHash | Pass |
| Vault webpage saved with default settings | `vault-snapshots.stack.ts` › a default save keeps reader text and an HTML archive shown in an empty sandbox | Pass |
| Vault webpage saved with optional visual snapshot enabled | `vault-snapshots.stack.ts` › with visual snapshots on, a save also keeps a full-page screenshot | Pass |
| AI enrichment adds tags without polluting manual tag list | `extension-capture.stack.ts` › promotes Stream captures in the workspace and accepts an AI tag | Pass |
| Item assigned to multiple Collections | `collections.stack.ts` › an item assigned to two collections appears in each without duplicating its blobs (both collections created in the sidebar, the item added to both at once from its page, each collection filter lists it; the API counts one member in each, and SQL plus the blob store show one asset row and no new blob files) | Pass |

### multimodal-search

| Scenario | Tests | Result |
| --- | --- | --- |
| Newly ingested item is searchable immediately by keyword | `search.stack.ts` › ingested items are searchable by keyword before any background pass | Pass |
| Passive Stream image becomes searchable by visual concept and OCR text locally | `search.stack.ts` › text search ranks uncaptioned images by concept … (Stream car and catalogue captures, which are never sent to a provider) | Pass |
| Vault image receives rich VLM caption and deep text embedding | `extension-capture.stack.ts` › promotes Stream captures … (vision and embedding provider calls, AI tags, description found by keyword) | Pass |
| Switching text embedding provider triggers clean re-indexable state | `embedding-reindex.final.ts` › changing the embedding model re-embeds Vault text without breaking other search | Pass |
| Multimodal text query retrieves both webpages and uncaptioned images | `search.stack.ts` › text search ranks uncaptioned images by concept … | Pass |
| Image search result links back to source webpage context | `search.stack.ts` › text search ranks uncaptioned images … (`sourcePageId`, Source page link) | Pass |
| Find similar images from an existing library image | `search.stack.ts` › pasted, recompressed and stored images find exact, near-duplicate and similar items (Vault and Images filters respected) | Pass |
| Reverse search with an uploaded or pasted image finds exact and visually similar hits | `search.stack.ts` › pasted, recompressed and stored images …; › text search ranks … (pasted photo links to its page) | Pass |

### telegram-bot

| Scenario | Tests | Result |
| --- | --- | --- |
| Bot receives updates behind NAT without inbound ports | `telegram.stack.ts` (all tests: the app long-polls `getUpdates` outbound; the overlay publishes no webhook route) | Pass, with one difference: the stack polls a local HTTP stand-in instead of `api.telegram.org` over HTTPS. `Violet.Tests/TelegramPollingWorkerTests.cs` checks the default Bot API URL and the `ApiBaseUrl` override. |
| Owner sends an uncompressed image document to the bot | `telegram.stack.ts` › saves an original document, a compressed photo and a link to Vault with actions | Pass |
| Owner sends a URL for server-side Vault capture | `telegram.stack.ts` › saves an original document … (forwarded post with a link) | Pass |
| Owner runs a `/search` query in Telegram | `telegram.stack.ts` › recalls with /search and /similar and runs inline actions | Pass |
| Owner searches visually using `/similar` with a photo | `telegram.stack.ts` › recalls with /search and /similar … (photo caption and reply forms; nothing saved) | Pass |
| Owner taps Find Similar on a bot result | `telegram.stack.ts` › recalls with /search and /similar … (plus Add Tag and Delete callbacks) | Pass |

### web-workspace

| Scenario | Tests | Result |
| --- | --- | --- |
| Switching between Masonry Gallery and Editorial view | `search.stack.ts` › tier filters and both layouts show only the chosen tier with session-loaded thumbnails | Pass |
| Pasting a clipboard image executes reverse Image-to-Image search | `search.stack.ts` › pasted, recompressed and stored images …; › text search ranks … | Pass |
| Clicking source webpage from an image search hit | `search.stack.ts` › text search ranks uncaptioned images … | Pass |
| Viewing a Vault HTML snapshot safely | `vault-snapshots.stack.ts` › a default save keeps reader text and an HTML archive shown in an empty sandbox | Pass |
| Promoting a Stream item and accepting an AI tag | `extension-capture.stack.ts` › promotes Stream captures in the workspace and accepts an AI tag | Pass |
| Enabling optional visual snapshots and revoking a paired extension | `vault-snapshots.stack.ts` › with visual snapshots on …; `extension-capture.stack.ts` › revoking the device in Settings blocks only its token | Pass |

## Counts

| Spec | Scenarios | Pass | Partial or not run on the stack | Not satisfied |
| --- | --- | --- | --- | --- |
| owner-auth | 13 | 13 | 0 | 0 |
| browser-extension | 9 | 6 | 3 | 0 |
| capture-lifecycle | 10 | 10 | 0 | 0 |
| multimodal-search | 8 | 8 | 0 | 0 |
| telegram-bot | 6 | 6 | 0 | 0 |
| web-workspace | 6 | 6 | 0 | 0 |
| **Total** | **52** | **49** | **3** | **0** |

The owner-auth natural-expiry case and the Telegram HTTPS-to-`api.telegram.org` case are counted as passes because the stack checks the scenario's behavior. Their notes above name the unit tests that cover the remaining condition.

## Not run on the stack

Playwright's Firefox cannot install an unpacked WebExtension, and no Firefox profile with `web-ext` is available here. `pnpm --filter extension build:firefox` builds the MV2 package, and the extension's Vitest suite runs the background, pairing, and capture code against the shared `wxt/browser` API. No manual Firefox check was done.

Chromium does not run unpacked extensions in incognito unless the user allows it on `chrome://extensions`, which automation cannot click. `extension/src/background/passiveCapture.test.ts` › "reads private state only from the browser tab record" and `vaultCapture.test.ts` › "refuses images in private windows …" cover the private-tab checks. No manual check was done.

Playwright cannot open or click Chrome's native context menu for "Save Image to Vault", and the menu click handler is not reachable from outside the service worker. The server side of that contract (a Vault `/api/ingest/image` with image URL, page URL, and title) runs on the stack in `capture-lifecycle.stack.ts`. `extension/src/background/vaultCapture.test.ts` › "saves the right-clicked image with its page address and title" covers the handler. No manual check was done.

## Findings

An earlier run found that Collections had no production entry point: only Development loopback routes could create a collection or add an item to one, so capture-lifecycle "Item assigned to multiple Collections" was not satisfied. The owner routes under `/api/library/collections` and `POST /api/library/items/{id}/collections` now cover this, with the sidebar and item page controls that the stack test drives. The Development collection routes were removed.

The owner routes allow four requests in flight per API process and answer the rest with `429`. When sign-in lands on the library, its thumbnail requests can fill those slots, and a session check sent at the same moment is refused. `owner-sign-in.final.ts` now repeats its session checks while the answer is `429`. In a large library a thumbnail can be refused the same way; the tests do not cover that case.

Direct image upload (`POST /api/library/save/image`) does not upgrade a Stream image with the same bytes. It creates a separate Vault item because uploads carry no URL context, and the image identity is the SHA-256 plus the canonical and source page URLs. An explicit re-save with the same context (the extension's context menu, or the same URL) upgrades the existing item as the spec describes. The tests follow the current design.
