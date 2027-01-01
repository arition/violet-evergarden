# Tasks

## 1. Persistence & Encrypted Key Ring

- [x] 1.1 Add the singleton `TelegramBotSettings` entity (`telegram_bot_settings` table with check constraints for token/bot identity, paired owner, and 32-byte pairing code hash/expiry) to `VioletDbContext`, generate the EF Core migration, and verify with `dotnet test` covering `VioletDbContextTests` schema/constraint assertions
- [x] 1.2 Implement `TelegramBotKeyRing` (reading `TelegramBot:OwnerSettings:KeyDirectory`, enforcing absolute path and persisted `key-*.xml` files without ephemeral fallback, protecting/unprotecting bot tokens with Data Protection) and verify with unit tests covering available, missing, and emptied key directories

## 2. Settings Service, Validation & Owner Endpoints

- [x] 2.1 Implement `TelegramBotSettingsStore` / configuration precedence (`Deployment`, `Owner`, `Unavailable` when both deployment credentials and key directory are set, deployment-only `TelegramBot:ApiBaseUrl`), token validation via Telegram `getMe` and `getWebhookInfo` (rejecting active webhooks without mutating them, preserving paired owner on same-bot rotation, clearing pairing on different-bot switch), and 5-minute SHA-256 pairing challenge creation/cancellation/consumption; verify with backend unit/integration tests
- [x] 2.2 Add owner-authenticated endpoints under `/api/auth/telegram` (`GET /settings`, `PUT /token`, `DELETE /token`, `POST /pairing`, `DELETE /pairing`, `DELETE /owner` with `HttpLoggingFields.None` and `signedLinksEnabled` reporting) in `OwnerAuthEndpoints`, and verify with API integration tests covering auth, mode enforcement, secret non-echoing, and webhook rejection

## 3. Dynamic Polling Lifecycle, Pairing Handshake & In-Bot Help

- [x] 3.1 Refactor `TelegramPollingWorker` and add `TelegramBotRuntime` so polling reacts dynamically to token save/rotate/remove and pairing changes without restart, cancels in-flight polls on revision change, reports live status (`Off`, `AwaitingPairing`, `Running`, `AuthError`, `Blocked`), and runs best-effort `setMyCommands` on startup; verify with `TelegramPollingWorkerTests` covering hot-start, rotation, removal, and 401/404 `AuthError` handling
- [x] 3.2 Add unpaired private-chat `/start <code>` constant-time pairing handshake before normal `TelegramOwnerAllowlist` dispatch (ignoring non-matching, expired, bot, or non-private messages, binding numeric user ID + display label, consuming the challenge, and sending a confirmation + quick guide) and verify with tests covering valid pairing, expired/wrong codes, and group/bot rejection
- [x] 3.3 Update `TelegramUpdateHandler` to reply to `/help` and `/start` (including `@botusername` command suffixes) from the paired owner with a concise plain-text capture and command guide, and verify with `TelegramRecallTests` / update handler tests

## 4. Website Settings UI & Documentation

- [x] 4.1 Add typed Telegram bot settings and pairing API helpers (`readTelegramSettings`, `saveTelegramBotToken`, `removeTelegramBot`, `startTelegramPairing`, `cancelTelegramPairing`, `unpairTelegramOwner`) to `src/web/src/lib/settingsApi.ts` and verify with TypeScript type-checking (`pnpm --dir src/web run type-check`)
- [ ] 4.2 Build `src/web/src/components/settings/TelegramBotSettingsForm.vue` and mount it in `src/web/src/views/SettingsView.vue` with live status badge, Owner-mode BotFather checklist, token save/rotate/remove controls, one-time pairing card (`t.me` deep link, copyable `/start <code>`, countdown timer, status polling), Deployment-mode read-only view, and shared usage guide with `SignedLinks__SigningKey` hint; verify with Vue component tests (`pnpm --dir src/web run test:unit`)
- [ ] 4.3 Document `TelegramBot__OwnerSettings__KeyDirectory` and website-managed Telegram pairing in `src/backend/README.md`, `README.md`, and `deploy/docker-compose.yml` comments, and verify documented env-var names match backend configuration keys

## 5. End-to-End Verification

- [ ] 5.1 Run full backend tests (`dotnet test src/backend/Violet.sln`), frontend formatting/lint/type-check/unit tests (`pnpm --dir src/web run type-check` and `pnpm --dir src/web run test:unit`), and verify existing deployment-mode Telegram E2E compatibility (`compose.e2e.yml`) remains intact
