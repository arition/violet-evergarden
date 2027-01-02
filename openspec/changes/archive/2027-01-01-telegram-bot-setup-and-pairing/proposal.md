# Proposal

## Why

Setting up Violet's Telegram bot currently requires editing container environment variables, manually calling Telegram's `getUpdates` API to discover the owner's numeric user ID, and restarting the backend. There is also no visibility or usage guidance for the Telegram bot on the website, and the bot silently ignores `/start` and `/help`. Allowing the owner to configure the bot token, pair their Telegram account via a one-time deep link, and view live status and instructions directly in Settings removes manual API steps and container restarts while preserving existing deployment-configured setups.

## What Changes

- **Owner-managed Telegram bot configuration (mirroring AI enrichment):**
  - Keep **Deployment** mode when `TelegramBot__Token` or `TelegramBot__OwnerUserId` is configured via environment variables (read-only status and usage instructions in Settings, no breaking change for existing deployments).
  - Enable **Owner** mode when those deployment variables are unset, storing the owner-entered bot token encrypted in PostgreSQL using a dedicated ASP.NET Core Data Protection key ring at `TelegramBot__OwnerSettings__KeyDirectory` (never falling back to ephemeral keys). Mark configuration `Unavailable` if both deployment credentials and the owner key directory are configured simultaneously.
  - Keep `TelegramBot__ApiBaseUrl` deployment-only so the UI cannot redirect Bot API traffic.
  - Validate submitted tokens against Telegram's `getMe` and `getWebhookInfo` APIs before saving; reject tokens with an active webhook with a clear warning instead of silently deleting it.
  - Preserve the existing paired owner when rotating a token for the same bot ID; clear pairing when switching to a different bot ID.
- **One-time deep-link owner pairing:**
  - Add owner-authenticated endpoints to read Telegram bot settings/status, save or remove the bot token, start or cancel a 5-minute one-time pairing challenge, and unpair the connected Telegram account.
  - Generate a single-use cryptographic pairing code (stored hashed in PostgreSQL with a 5-minute expiry) and a clickable `https://t.me/<bot_username>?start=<code>` deep link plus copyable `/start <code>` fallback.
  - Run the Telegram polling worker dynamically so it starts, reloads, or stops without container restarts. While unpaired with an active pairing challenge, accept only `/start <code>` from a private non-bot chat, verify the code in constant time, bind the sender's numeric Telegram user ID (and display label), consume the challenge, and reply with a confirmation and quick-start guide. Ignore all other messages while unpaired.
- **Website Settings UI and instructions:**
  - Add a **Telegram bot** section to `/settings` displaying live status (`Off`, `Awaiting pairing`, `Running`, `Auth error`, `Blocked`), bot `@username`, and paired account details.
  - In Owner mode, guide the owner through BotFather setup (`/newbot`, `/setjoingroups` disabled, inline mode disabled), token entry (never echoed back after save), one-time deep-link pairing with live status polling and countdown, and token rotation / unpair / remove actions.
  - In both Deployment and Owner modes, display a concise usage guide covering Vault capture (URLs, photos, uncompressed image documents, forwards), search (`/search`, `/similar`), and inline actions (including a live hint when `SignedLinks__SigningKey` is not configured).
- **In-bot onboarding and help:**
  - Reply to `/help` (and `/start` when already paired) in the owner's private chat with a concise plain-text capture and command guide.
  - Register `/search`, `/similar`, and `/help` via best-effort `setMyCommands` when polling starts so Telegram's `/` command menu surfaces them.

## Capabilities

### New Capabilities
- `telegram-bot-management`: Owner-managed and deployment-managed Telegram bot configuration, encrypted token storage, dynamic polling lifecycle, one-time deep-link owner pairing, website Settings UI with setup/usage instructions, and in-bot `/help` and `/start` guidance.

### Modified Capabilities
<!-- None: no existing capability under openspec/specs/ is modified. -->

## Impact

- **Database / Persistence (`Violet.Infrastructure`):** New singleton `telegram_bot_settings` table (encrypted bot token, bot ID/username, paired owner user ID and display label, hashed pairing code and expiry, revision/timestamps) and EF Core migration.
- **Backend API & Worker (`Violet.Api`):** New `TelegramBotKeyRing`, `TelegramBotSettings` service, owner-authenticated endpoints under `/api/auth/telegram/...`, dynamic `TelegramPollingWorker` lifecycle, pairing handshake handling before normal owner allowlist dispatch, `/help` & `/start` replies in `TelegramUpdateHandler`, and `setMyCommands` / `getMe` / `getWebhookInfo` calls in `TelegramBotTransport` / validation client.
- **Frontend (`src/web`):** New Telegram bot API client helpers in `src/web/src/lib/settingsApi.ts` and a new `TelegramBotSettingsForm.vue` section in `src/web/src/views/SettingsView.vue` with unit tests.
- **Deployment & Docs:** Document `TelegramBot__OwnerSettings__KeyDirectory` in `deploy/docker-compose.yml` comments / `README.md` / `src/backend/README.md` alongside existing key-directory env vars.
