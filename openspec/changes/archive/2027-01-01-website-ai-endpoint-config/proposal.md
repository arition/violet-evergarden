# Proposal

## Why

Violet already has an AI enrichment section in `/settings`, but a fresh deployment locks it into read-only `Deployment` mode unless the operator configures `DeepEnrichment__OwnerSettings__AllowedBaseUrls`, restricts the UI to a dropdown of prelisted URLs, rejects API keys unless `DeepEnrichment__OwnerSettings__KeyDirectory` is manually mounted, blocks non-private HTTP endpoints and HTTP bearer keys, and keeps semantic search query embedding (`HybridSearch__AllowExternalQueryEmbeddings`) hidden behind an environment variable. For a single-owner self-hosted archive, the owner should be able to open Settings and configure any OpenAI-compatible vision or text embedding endpoint out of the box without fighting environment flags.

## What Changes

- **Owner-managed AI settings by default**: Start in `Owner` management mode whenever deployment provider environment variables (`DeepEnrichment:Revision`, `DeepEnrichment:Vision:*`, `DeepEnrichment:Embeddings:*`) are unset. Deployment provider variables continue to lock Settings into read-only `Deployment` mode when explicitly configured.
- **Unrestricted free-form endpoint URLs and HTTP/HTTPS keys** (**BREAKING**): Remove the operator `DeepEnrichment:OwnerSettings:AllowedBaseUrls` allowlist gate, `AllowPrivateHttp` opt-in flags, private-IP-only HTTP transport filtering, and the restriction blocking API keys on `http://` endpoints. Accept any syntactically valid `http://` or `https://` API base URL with or without an API key, and remove `allowedBaseUrls` from the provider settings API response.
- **Out-of-the-box ASP.NET Core Data Protection key storage**: Continue encrypting owner-entered provider API keys with ASP.NET Core Data Protection (purpose-bound to operation and canonical base URL) before saving ciphertext in PostgreSQL. Wire a persistent named Docker volume (`data-protection-keys:/data/keys`) and `DeepEnrichment__OwnerSettings__KeyDirectory=/data/keys` by default in `deploy/docker-compose.yml` (with `/data/keys` pre-created for `$APP_UID` in `deploy/app.Dockerfile`), and fall back to ASP.NET Core Data Protection's persistent local key directory when `KeyDirectory` is unset outside Docker.
- **Website toggle for semantic search query embeddings**: Persist a `send_search_queries` setting in `deep_provider_settings` (via an EF Core migration) and expose a switch in `/settings` so the owner can control whether hybrid search (web and Telegram) sends search queries to the configured embedding provider without triggering a Vault re-index.
- **Settings UI updates**: Replace the endpoint `<select>` dropdown in `ProviderFields.vue` with a free-form URL `<Input type="url">`, enable API key entry on both `http://` and `https://` endpoints, and add the semantic search query switch (defaulting to enabled when turning on text embeddings).

## Capabilities

### New Capabilities
- `ai-provider-management`: Owner-first configuration of OpenAI-compatible vision and text embedding endpoints from the website Settings page, including unrestricted `http://`/`https://` endpoint URLs, Data Protection encrypted API key persistence in PostgreSQL, semantic search query embedding control, deployment-mode read-only precedence, and background re-indexing semantics.

### Modified Capabilities
<!-- None; no existing synced capability in openspec/specs/ covers Deep Enrichment provider configuration. -->

## Impact

- **Backend**: `Violet.Infrastructure/Enrichment` (`DeepEnrichmentOptions`, `DeepEnrichmentSettings`, `OpenAiDeepClient`), `Violet.Infrastructure/Search` (`HybridSearch`), `Violet.Infrastructure/Persistence` (`DeepProviderSettings`, `VioletDbContext`, new EF Core migration), `Violet.Api` (`DeepProviderKeyRing`, `DeepEnrichmentEndpoints`).
- **Frontend**: `src/web/src/lib/settingsApi.ts`, `src/web/src/components/settings/ProviderSettingsForm.vue`, `src/web/src/components/settings/ProviderFields.vue`.
- **Deployment & Docs**: `deploy/app.Dockerfile`, `deploy/docker-compose.yml`, `README.md`, `src/backend/README.md`, `src/web/README.md`.
- **Tests**: `DeepEnrichmentOptionsTests.cs`, `DeepProviderSettingsTests.cs`, `HybridSearchTests.cs`, `DeepEnrichmentTests.cs`, `SettingsView.test.ts`.
