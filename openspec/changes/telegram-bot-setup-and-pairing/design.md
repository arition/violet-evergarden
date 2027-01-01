# Design

## Context

See `proposal.md` for motivation and scope, and `specs/telegram-bot-management/spec.md` for normative requirements.

Today, Violet's Telegram bot (`TelegramPollingWorker.cs`, `TelegramOwnerAllowlist.cs`, `TelegramUpdateHandler.cs`, `TelegramBotTransport.cs`) reads `TelegramBot:Token`, `TelegramBot:OwnerUserId`, and `TelegramBot:ApiBaseUrl` once on process startup and exits permanently if either credential is missing or rejected. Meanwhile, AI enrichment (`DeepEnrichmentSettings.cs`, `DeepProviderKeyRing.cs`, `DeepEnrichmentEndpoints.cs`, `ProviderSettingsForm.vue`) already establishes Violet's pattern for owner-managed encrypted settings with a `Deployment` vs `Owner` vs `Unavailable` precedence model, dedicated Data Protection key directory (required because `deploy/docker-compose.yml` mounts the container root filesystem read-only), and live Settings UI feedback.

## Goals / Non-Goals

**Goals:**
- Reuse Violet's established `Deployment` / `Owner` / `Unavailable` precedence model and dedicated Data Protection key ring pattern for Telegram bot credentials.
- Enable zero-restart bot token setup, rotation, removal, and one-time deep-link owner pairing from `/settings`.
- Keep all bot tokens, pairing codes, and Telegram error payloads out of API responses, HTTP logs, and application logs.
- Preserve full backward compatibility for existing deployment-configured instances and E2E stacks (`compose.e2e.yml`).

**Non-Goals:**
- Webhook ingress mode or multi-owner/group Telegram support (remains single-owner private-chat long-polling).
- Manual numeric Telegram user ID entry in Owner mode (pairing is strictly via one-time deep link / `/start <code>`).
- Automatically deleting an existing webhook on a user's bot (reject and warn instead).
- Adding a separate `/telegram` route (lives as a dedicated section on `/settings`).

## Decisions

### 1. Configuration Precedence & Data Protection Key Ring
- **Decision:** Mirror `DeepEnrichmentSettings` and `DeepProviderKeyRing`:
  - `TelegramBot:Token` or `TelegramBot:OwnerUserId` set (and `TelegramBot:OwnerSettings:KeyDirectory` unset) → `Deployment` mode (read-only in Settings).
  - Both deployment credentials unset → `Owner` mode. Token storage requires `TelegramBot:OwnerSettings:KeyDirectory` (absolute path, existing directory with persisted `key-*.xml` files, application name `"Violet.TelegramBot"`, protector purpose `"TelegramBotToken"`). Never fall back to ephemeral keys.
  - Both deployment credentials AND `TelegramBot:OwnerSettings:KeyDirectory` set → `Unavailable` mode with `Blocked` status; polling does not start.
  - `TelegramBot:ApiBaseUrl` stays deployment-only (validated as HTTP/HTTPS origin without path/query/fragment/userinfo) and is shared by both token validation and long-polling.
- **Alternative considered:** Reusing `OwnerAuth__TotpKeyDirectory` or `DeepEnrichment__OwnerSettings__KeyDirectory` as a shared key ring. Rejected because Violet intentionally isolates key rings per subsystem (`Violet.OwnerTotp`, `Violet.DeepEnrichment`), making rotation and operator permissions explicit.

### 2. Persistence Schema (`telegram_bot_settings`)
- **Decision:** Add a singleton table `telegram_bot_settings` (`id = 1`, check constraint `ck_telegram_bot_settings_singleton`) via an EF Core migration:
  - `id` (`int`, PK, value = 1)
  - `revision` (`bigint`, `> 0`, incremented on every mutation so the polling worker and UI detect changes cleanly)
  - `protected_bot_token` (`bytea`, nullable)
  - `bot_id` (`bigint`, nullable)
  - `bot_username` (`text`, nullable)
  - `owner_user_id` (`bigint`, nullable, `> 0`)
  - `owner_display_name` (`text`, nullable — e.g. `@username` or first/last name snapshot for display in Settings)
  - `owner_paired_at` (`timestamptz`, nullable)
  - `pairing_code_hash` (`bytea`, nullable — 32-byte SHA-256 hash when a challenge is active)
  - `pairing_expires_at` (`timestamptz`, nullable)
  - `updated_at` (`timestamptz`)
  - Check constraints enforcing consistency: `(protected_bot_token IS NULL) = (bot_id IS NULL)`, `owner_user_id IS NULL OR bot_id IS NOT NULL`, `(pairing_code_hash IS NULL) = (pairing_expires_at IS NULL)`, `pairing_code_hash IS NULL OR octet_length(pairing_code_hash) = 32`, `pairing_code_hash IS NULL OR bot_id IS NOT NULL`.
- **Rationale:** Storing the pairing challenge hash in PostgreSQL instead of process memory survives restarts and works consistently if a second replica briefly runs during rolling updates. Storing only the SHA-256 hash ensures a database snapshot never leaks a live pairing code.

### 3. Token Validation Before Persistence
- **Decision:** On `PUT /api/auth/telegram/token`, validate token syntax locally (`{botId}:{secret}`), then use the configured `TelegramBot` `HttpClient` (which strips loggers and disables redirects/cookies/proxies) and optional `TelegramBot:ApiBaseUrl` to call:
  1. `getMe` — confirms the token is valid and returns `bot.Id` and `bot.Username`.
  2. `getWebhookInfo` — if `webhookInfo.Url` is non-empty, reject with `409 Conflict` and a fixed message warning that an active webhook is configured on this bot.
  - On `401`/`404` from Telegram, reject with `400 Bad Request` and a fixed message without echoing the token. On network/timeout errors, reject with `503 Service Unavailable`.
  - If `bot.Id` matches the existing stored `bot_id`, keep `owner_user_id`, `owner_display_name`, and `owner_paired_at`. If `bot.Id` differs, clear owner pairing and any active pairing challenge.
- **Alternative considered:** Auto-calling `deleteWebhook` on save. Rejected to avoid silently breaking another service if the owner pastes the wrong bot token.

### 4. One-Time Pairing Challenge & Poller Handshake
- **Decision:**
  - `POST /api/auth/telegram/pairing` requires `Owner` mode and a saved bot token with a non-empty `bot_username`. Generates 32 random bytes encoded as unpadded base64url (43 chars — fits Telegram's 1–64 char `[A-Za-z0-9_-]` deep-link payload limit), stores `SHA256(code)` with `now + 5 minutes`, and returns `{ code, deepLink: "https://t.me/<username>?start=<code>", expiresAt }`.
  - While `owner_user_id` is null and a bot token is configured, `TelegramPollingWorker` polls Telegram updates. When it receives a `Message` with `SenderChat == null`, `SenderBusinessBot == null`, `From is { IsBot: false }`, and `Chat is { Type: ChatType.Private, IsDirectMessages: false }` where `Chat.Id == From.Id`, it checks if the message text is `/start <payload>`.
  - If so, it opens a scope, loads the active `telegram_bot_settings` row, checks `pairing_expires_at > now`, and compares `SHA256(payload)` against `pairing_code_hash` with `CryptographicOperations.FixedTimeEquals`.
  - On match, it atomically updates `owner_user_id = message.From.Id`, `owner_display_name = FormatDisplayName(message.From)`, `owner_paired_at = now`, clears `pairing_code_hash` and `pairing_expires_at`, increments `revision`, replies `"Paired with Violet."` plus the short usage guide, and notifies the worker to transition into normal paired dispatch.
  - All other updates while unpaired are silently dropped and acknowledged (advancing `offset` so they never stall later updates).
- **Rationale:** Matches Violet's existing `PairView` / `DeviceAuthEndpoints` security posture (32-byte base64url secret, SHA-256 at rest, constant-time verification, short TTL, zero oracle replies to strangers).

### 5. Dynamic `TelegramPollingWorker` Lifecycle & Runtime Status
- **Decision:** Introduce a singleton `TelegramBotRuntime` coordinator (holding a `SemaphoreSlim` / reload signal and thread-safe runtime state: `Off`, `AwaitingPairing`, `Running`, `AuthError`, `Blocked`) plus a `TelegramBotSettings` service (similar to `DeepEnrichmentSettings`).
  - In `Deployment` mode: validates env vars once; if valid, resolves bot username via best-effort `getMe` on startup (for Settings display), runs `setMyCommands` best-effort, and polls with fixed `ownerUserId`. If Telegram returns 401/404, sets runtime status to `AuthError` and stops polling.
  - In `Owner` mode: watches for `revision` changes via both an in-process signal (triggered immediately by Settings endpoints) and a lightweight periodic DB check (e.g., every 2 seconds when idle or between poll cycles) so external DB changes or restarts converge automatically.
  - When a token revision changes, cancels the active long-poll `CancellationTokenSource` immediately so the worker switches to the new token (or stops cleanly if removed) without waiting for the 25-second poll timeout.
  - On HTTP 401/404 during polling in Owner mode, marks that `revision` as `AuthError` and waits until `revision` changes (i.e., owner rotates or removes the token) rather than hammering Telegram in a tight loop.
  - On starting a valid polling session, calls `setMyCommands` best-effort with `search`, `similar`, and `help` (swallowing any error with a fixed warning log).

### 6. Owner API Surface (`/api/auth/telegram/...`)
Mapped on the existing owner auth route group (`OwnerAuthEndpoints`, which enforces HTTPS, `Origin`, request deadlines, and `HttpLoggingFields.None`):
- `GET /api/auth/telegram/settings` → returns `TelegramBotSettingsView`:
  - `management`: `'Deployment' | 'Owner' | 'Unavailable'`
  - `status`: `'Off' | 'AwaitingPairing' | 'Running' | 'AuthError' | 'Blocked'`
  - `canStoreBotToken`: `boolean`
  - `hasBotToken`: `boolean`
  - `botUsername`: `string | null`
  - `isPaired`: `boolean`
  - `ownerDisplayName`: `string | null`
  - `ownerPairedAt`: `string | null`
  - `pairingExpiresAt`: `string | null` (non-null only if an unexpired challenge exists; never returns the code on GET)
  - `signedLinksEnabled`: `boolean` (whether `SignedLinks:SigningKey` is configured, used for the Settings usage hint)
- `PUT /api/auth/telegram/token` → body `{ token: string }`; validates via `getMe` + `getWebhookInfo`, encrypts & persists, signals worker, returns updated `TelegramBotSettingsView`.
- `DELETE /api/auth/telegram/token` → removes token, bot identity, pairing, and challenge; signals worker to stop; returns updated `TelegramBotSettingsView`.
- `POST /api/auth/telegram/pairing` → creates 5-min challenge; returns `{ code, deepLink, expiresAt, settings }`.
- `DELETE /api/auth/telegram/pairing` → cancels active challenge; returns updated `TelegramBotSettingsView`.
- `DELETE /api/auth/telegram/owner` → clears paired owner (`owner_user_id`, display name, paired timestamp) and any challenge while keeping the bot token; signals worker; returns updated `TelegramBotSettingsView`.

### 7. In-Bot `/help` & `/start` Guidance
- **Decision:** In `TelegramUpdateHandler.HandleMessageAsync`, recognize `/help` and `/start` (including `/help@botname` or `/start@botname` suffix stripping if Telegram appends `@username` from the command menu) when already paired, and reply with a concise plain-text guide listing:
  - Saving to Vault (send links, photos, uncompressed image files, or forwards)
  - `/search <query>` — search saved pages and images
  - `/similar` — send a photo with `/similar` caption or reply `/similar` to an image
  - `/help` — show this guide

### 8. Website Settings UI (`TelegramBotSettingsForm.vue`)
- **Decision:** Add a `TelegramBotSettingsForm.vue` section to `src/web/src/views/SettingsView.vue` (following `ProviderSettingsForm.vue` and `PairedDeviceList.vue` conventions: Tailwind CSS, shadcn-vue components, `Badge`, `Button`, `Input`, `Separator`, accessible status regions, `session-ended` emit on `401`).
  - Status badge mapped to `Off`, `Awaiting pairing`, `Running`, `Auth error`, `Blocked`.
  - **Owner mode:**
    - If `!canStoreBotToken`: clear notice telling the operator to mount `TelegramBot__OwnerSettings__KeyDirectory`.
    - Step 1 (no token): collapsible or concise BotFather checklist (`/newbot`, `/setjoingroups` → Disable, inline mode off) + password-type token input + Save button.
    - Step 2 (token saved, unpaired): shows `@botUsername`, "Start pairing" button → reveals clickable `Open @<botUsername> in Telegram` deep-link button (`rel="noopener noreferrer" target="_blank"`), copyable `/start <code>` command, live countdown timer, and "Cancel" button. While pairing is active, polls `GET /api/auth/telegram/settings` every 2.5 seconds (pausing when hidden or expired) until `isPaired` becomes `true`.
    - Step 3 (paired): shows `@botUsername`, paired account label/timestamp, inline controls to Rotate token, Unpair account, or Remove bot.
  - **Deployment mode:** Read-only status summary (`@botUsername` when known, runtime badge) explaining settings are managed by the deployment environment.
  - **Usage guide (both modes):** Compact reference of capture inputs, `/search`, `/similar`, inline actions, and a subtle note when `signedLinksEnabled === false` that "View Snapshot" and "View Image" buttons require `SignedLinks__SigningKey`.

## Risks / Trade-offs

- **[Risk] Active long-poll blocks shutdown or token rotation for up to 25 seconds** → Mitigation: Cancel a per-session linked `CancellationTokenSource` immediately when `TelegramBotRuntime` receives a config-change signal, so `GetUpdates` aborts promptly.
- **[Risk] Polling with an active webhook triggers Telegram `409 Conflict` loops** → Mitigation: Validate via `getWebhookInfo` before saving in Owner mode and refuse tokens with an active webhook. If a webhook is later added externally, existing exponential backoff in `TelegramPollingWorker` prevents tight retry loops.
- **[Risk] Pairing code leakage via browser history, server logs, or DB dumps** → Mitigation: Pairing code is returned only in the `POST /api/auth/telegram/pairing` response body (`HttpLoggingFields.None`), stored only as a SHA-256 hash in PostgreSQL, expires in 5 minutes, and is single-use.
- **[Risk] Token leakage in Telegram.Bot SDK exceptions** → Mitigation: Continue using the dedicated `TelegramBot` `HttpClient` with `.RemoveAllLoggers()` and catch/translate all SDK exceptions into fixed strings before logging or returning HTTP problem details.
- **[Risk] Key directory missing or emptied after token was saved** → Mitigation: Mirror `DeepProviderKeyRing.RequireStoredKeys()`; if decryption fails at runtime, transition status to `Blocked` and log a fixed warning without crashing the API host.

## Migration Plan

1. Add EF Core migration for `telegram_bot_settings` (`dotnet ef migrations add TelegramBotSettings`) and apply via the existing `migrate` service / `efbundle`.
2. Deploy backend and frontend together. Existing deployments using `TelegramBot__Token` and `TelegramBot__OwnerUserId` automatically enter `Deployment` mode with zero configuration changes.
3. Operators opting into website-managed Telegram setup remove `TelegramBot__Token` / `TelegramBot__OwnerUserId`, mount a persistent writable key directory, and set `TelegramBot__OwnerSettings__KeyDirectory` to that path.
4. Rollback: Removing the migration or reverting the image restores startup-only env-var behavior; no existing tables are modified.
