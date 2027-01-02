# Tasks

## 1. Persistence & Data Protection Key Ring

- [ ] 1.1 Add `EmbeddingsSendSearchQueries` (`embeddings_send_search_queries`, default `false`) to `DeepProviderSettings`, update the `deep_provider_settings` check constraint in `VioletDbContext` so it is `false` when `embeddings_base_url` is null, and generate the EF Core migration; verify with `dotnet build` in `src/backend` and verify the migration snapshot and PostgreSQL schema tests pass.
- [ ] 1.2 Update `DeepProviderKeyRing` in `src/backend/Violet.Api/DeepProviderKeyRing.cs` so an explicit `DeepEnrichment:OwnerSettings:KeyDirectory` uses (and creates if writable) that absolute directory and an unset value falls back to ASP.NET Core Data Protection's persistent local key directory (verifying writability and stored `key-*.xml` files without silently using an ephemeral key ring); verify with unit/integration tests covering default key storage, explicit directory storage, and unwritable/missing key ring failure.

## 2. Backend Provider Settings, Transport, and Hybrid Search

- [ ] 2.1 Update `DeepEnrichmentOptions` and `OpenAiDeepClient` to accept any syntactically valid `http://` or `https://` base URL with optional bearer API keys, carry `SendSearchQueries` on `DeepEnrichmentOptions` outside `Signature` and `EmbeddingModelId`, and remove the `IsPrivateAddress` socket filter while keeping fixed routes, no redirects/cookies/proxy, timeouts, and response size caps; update `DeepEnrichmentOptionsTests.cs` and `DeepEnrichmentTests.cs` and verify `dotnet test --filter "FullyQualifiedName~DeepEnrichment"` passes.
- [ ] 2.2 Update `DeepEnrichmentSettings` to enter `Owner` management mode by default whenever no deployment provider keys are configured, remove `AllowedBaseUrls` and `AllowPrivateHttp` gating and the `allowedBaseUrls` response field, persist and return `sendsSearchQueries` on `PUT`/`GET /api/auth/deep-enrichment/settings` (normalizing to `false` when embeddings are off and defaulting to `true` when omitted with embeddings on), and preserve `Deployment` read-only precedence and `Unavailable` handling for invalid deployment settings; update `DeepProviderSettingsTests.cs` and verify `dotnet test --filter "FullyQualifiedName~DeepProviderSettingsTests"` passes.
- [ ] 2.3 Update `HybridSearch` to use `DeepEnrichmentOptions.SendSearchQueries` when `IsOwnerManaged` is true and `HybridSearchOptions.AllowExternalQueryEmbeddings` in deployment mode (covering both web `/api/search` and Telegram `/search`), add tests in `HybridSearchTests.cs` verifying toggling query embeddings takes effect without incrementing the index generation or re-indexing Vault items, and update `src/backend/README.md` to document owner-first configuration, Data Protection key storage, and the search query toggle; verify `dotnet test --filter "FullyQualifiedName~HybridSearchTests"` passes.

## 3. Docker & Deployment Configuration

- [ ] 3.1 Update `deploy/app.Dockerfile` to pre-create `/data/keys` owned by `$APP_UID`, add the `data-protection-keys:/data/keys` named volume and `DeepEnrichment__OwnerSettings__KeyDirectory: /data/keys` environment variable to `app` in `deploy/docker-compose.yml`, and update `README.md` setup and backup documentation; verify Compose validation passes with `docker compose` config checks (`deploy/docker-compose.yml` and with `deploy/docker-compose.renderer.yml`).

## 4. Website Settings UI & E2E Tests

- [ ] 4.1 Update `src/web/src/lib/settingsApi.ts`, `src/web/src/components/settings/ProviderFields.vue`, and `src/web/src/components/settings/ProviderSettingsForm.vue` to remove `allowedBaseUrls`, replace the endpoint dropdown with a free-form `http(s)` URL input with client-side syntax validation, allow API keys on both `http://` and `https://` endpoints, reset `keep` to `clear` when the canonical endpoint changes, expose the "Use this provider for search queries" switch (defaulting to enabled when turning text embeddings on for the first time), and update deployment/unavailable copy; update `SettingsView.test.ts` and `src/web/README.md` and verify `pnpm --filter web test`, `pnpm --filter web lint`, `pnpm --filter web format:check`, and `pnpm --filter web build` pass.
- [ ] 4.2 Update `src/web/e2e/settings.spec.ts` (mocked E2E) and `src/web/e2e-stack/` (`stack/compose.e2e.yml` and `owner-bootstrap.setup.ts`) to remove `AllowedBaseUrls` / `AllowPrivateHttp` and enter free-form provider URLs in Settings, adding E2E coverage for configuring a custom endpoint and toggling search query embeddings; verify `pnpm --filter web test:e2e` passes.

## 5. Final Verification

- [ ] 5.1 Run the full backend test suite (`dotnet test` in `src/backend`), web test/lint/format/build/E2E checks (`pnpm --filter web test`, `lint`, `format:check`, `build`, `test:e2e`), and `openspec validate website-ai-endpoint-config` to confirm all requirements and scenarios are satisfied end to end.
