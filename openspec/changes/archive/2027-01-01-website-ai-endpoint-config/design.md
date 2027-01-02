# Design

## Context

See [proposal.md](proposal.md) for motivation and scope, and [specs/ai-provider-management/spec.md](specs/ai-provider-management/spec.md) for observable requirements.

Today, Violet already persists owner-managed AI providers in PostgreSQL (`deep_provider_settings`) and renders a settings form in `ProviderSettingsForm.vue` / `ProviderFields.vue`. However, five design choices block zero-config website setup:

1. `DeepEnrichmentSettings` defaults to `Management = Deployment` whenever `DeepEnrichment:OwnerSettings:AllowedBaseUrls:0` is unset, even if no deployment provider settings exist.
2. `DeepEnrichmentSettings` and `ProviderFields.vue` constrain endpoints to an operator allowlist dropdown and forbid bearer keys on `http://` endpoints.
3. `OpenAiDeepClient.ConnectAsync` filters `http://` DNS answers to loopback, RFC 1918, and IPv6 ULA (`IsPrivateAddress`), blocking Tailscale (`100.64.0.0/10`) and other HTTP endpoints.
4. `DeepProviderKeyRing` requires an explicitly configured `DeepEnrichment:OwnerSettings:KeyDirectory` that already exists, while `deploy/docker-compose.yml` runs `app` with `read_only: true` and mounts no key directory.
5. `HybridSearch` reads `HybridSearchOptions.AllowExternalQueryEmbeddings` exclusively from startup configuration (`false` by default), so embeddings configured from the website are never queried during search.

## Goals / Non-Goals

**Goals:**
- Make `/settings` immediately usable for configuring OpenAI-compatible vision and text embedding endpoints on a fresh deployment without setting extra environment variables.
- Allow any syntactically valid `http://` or `https://` endpoint URL with optional bearer API keys, while retaining fixed-route HTTP transport hygiene and write-only Data Protection key encryption.
- Persist Data Protection keys across container and local restarts out of the box, keeping key material separated from PostgreSQL dumps.
- Let the owner toggle semantic search query embeddings from `/settings` with live multi-replica propagation and zero unnecessary Vault re-indexing.

**Non-Goals:**
- Adding an interactive "Test connection" or remote `/models` discovery endpoint (can be explored separately if needed).
- Changing local CPU inference (`RapidOCR` / `SigLIP`) or deployment-mode read-only semantics when operator provider variables are explicitly configured.
- Changing TOTP or Telegram Data Protection key ring directories (`OwnerAuth:TotpKeyDirectory` and `TelegramBot:OwnerSettings:KeyDirectory` remain independent).

## Decisions

### 1. Owner-first management resolution and unrestricted HTTP/HTTPS endpoints

**Decision:** In `DeepEnrichmentSettings`, check whether any deployment key (`Revision`, `Vision:*`, `Embeddings:*`) is configured. If none are set, enter `DeepProviderManagement.Owner` immediately. If any deployment key is set, validate via `DeepEnrichmentOptions` (`Deployment` if valid, `Unavailable` if invalid). Remove `OwnerSettings:AllowedBaseUrls` and `OwnerSettings:AllowPrivateHttp` handling, remove `allowedBaseUrls` from `DeepProviderSettingsView`, allow both `http://` and `https://` with optional bearer keys in `DeepEnrichmentOptions.CanonicalizeBaseUrl` and `DeepEnrichmentSettings.ParseProvider`, and remove the `IsPrivateAddress` filter from `OpenAiDeepClient.ConnectAsync`.

**Rationale:** Violet is a single-owner self-hosted archive; forcing the owner to edit container environment variables to add or change an AI endpoint (or blocking Tailscale/LAN HTTP endpoints with local proxy tokens) adds friction without matching the single-owner model. Ignoring removed `OwnerSettings:AllowedBaseUrls` / `AllowPrivateHttp` keys instead of failing startup ensures existing deployments upgrade cleanly without entering `Unavailable`.

**Alternatives considered:**
- *Keep `AllowedBaseUrls` as an optional operator restriction*: Adds branching and an extra UI mode (`<select>` vs `<input>`) for a guardrail the owner does not want.
- *Allow private-network HTTP only*: Still blocks Tailscale CGNAT (`100.64.0.0/10`) and custom HTTP gateways.

### 2. ASP.NET Core Data Protection key ring persistence out of the box

**Decision:** Keep encrypting provider API keys with ASP.NET Core Data Protection (`Violet.DeepEnrichment` application name, purpose-bound to `("DeepProviderApiKey", provider, canonicalBaseUrl)`) so ciphertext in `deep_provider_settings` stays bound to one operation and endpoint. Resolve the key ring directory in `DeepProviderKeyRing` as follows:
1. If `DeepEnrichment:OwnerSettings:KeyDirectory` is set, require an absolute path and use it (creating the directory if missing when the parent is writable).
2. If unset, fall back to a persistent local directory under `Environment.SpecialFolder.LocalApplicationData` (`ASP.NET/DataProtection-Keys`, falling back to `$HOME/.aspnet/DataProtection-Keys` on Unix when `LocalApplicationData` is empty), creating it if writable.
3. Never fall back to an ephemeral in-memory key ring: `IsAvailable` returns `true` only when the resolved directory exists and is writable (and `RequireStoredKeys()` continues to verify `key-*.xml` files exist on disk after `Protect` and before `Unprotect`).

For Docker Compose:
- Pre-create `/data/keys` owned by `$APP_UID` in `deploy/app.Dockerfile` (copied from an empty directory in the `backend` stage with `--chown=$APP_UID:$APP_UID`, since the chiseled runtime image has no shell).
- Add a named volume `data-protection-keys:/data/keys` in `deploy/docker-compose.yml` and set `DeepEnrichment__OwnerSettings__KeyDirectory: /data/keys` on `app`.

**Rationale:** Preserves true cryptographic separation between PostgreSQL backups and encryption keys while working out of the box on `read_only: true` containers and bare local runs, with zero new NuGet packages or database tables. Keeping `"Violet.DeepEnrichment"` as the application name ensures existing encrypted keys remain readable after upgrading.

**Alternatives considered:**
- *Store Data Protection XML keys in PostgreSQL (`Microsoft.AspNetCore.DataProtection.EntityFrameworkCore`)*: Adds a dependency and table, and places master keys alongside ciphertext in the same database backup unless an external master secret is also provisioned.
- *Store plaintext keys in PostgreSQL when `KeyDirectory` is unset*: Avoids key directory management but gives up encryption at rest and purpose-binding.

### 3. Owner-controlled semantic search query toggle outside index signature

**Decision:** Add a non-null boolean column `embeddings_send_search_queries` (default `false`) to `deep_provider_settings` via a new EF Core migration, constrained with `(embeddings_base_url IS NOT NULL OR NOT embeddings_send_search_queries)` to match `embeddings_send_dimensions`.
- Add `bool? SendsSearchQueries` to `DeepProviderSettingsInput` (accepted only at top level or on `Embeddings`; placing `bool? SendsSearchQueries` on `DeepProviderSettingsInput` mirrors `DeepProviderSettingsView.SendsSearchQueries` and avoids rejecting requests when `Embeddings` is `null` by normalizing to `false` when embeddings are off, and defaulting to `true` when omitted with embeddings enabled).
- Carry `bool SendSearchQueries { get; init; }` on `DeepEnrichmentOptions`, explicitly **excluded** from `Signature` and `EmbeddingModelId`.
- In `HybridSearch`, inject the scoped `DeepEnrichmentOptions` alongside `HybridSearchOptions`, and compute `allowQueryEmbeddings = deepOptions.IsOwnerManaged ? deepOptions.SendSearchQueries : options.AllowExternalQueryEmbeddings`.
- In `DeepEnrichmentSettings.DescribeAsync`, report `sendsSearchQueries` from the owner's stored row (`row?.EmbeddingsSendSearchQueries ?? false`) in `Owner` mode, and `search.AllowExternalQueryEmbeddings` in `Deployment` / `Unavailable` modes.

**Rationale:** Because `SendSearchQueries` is excluded from `Signature`, saving a toggle change increments `revision` (causing every replica to refresh within ~1 second via `DeepEnrichmentSettingsRefresher`) while `DeepEnrichmentIndex.ReconcileAsync` keeps `generation` unchanged — so Vault items are not re-indexed. Routing the flag through `HybridSearch` automatically covers both web `/api/search` and Telegram `/search`.

**Alternatives considered:**
- *Store the toggle in `system_settings`*: Splits embedding privacy settings across two tables and loses atomic revision propagation with `deep_provider_settings`.
- *Include `SendSearchQueries` in `Signature`*: Would unnecessarily re-embed the entire Vault whenever the owner flips query embedding on or off.

### 4. Settings UI free-form URL input and search toggle

**Decision:**
- In `src/web/src/lib/settingsApi.ts`, remove `allowedBaseUrls` from `ProviderSettingsView` and add `sendsSearchQueries?: boolean` to `saveProviderSettings` input.
- In `ProviderFields.vue`, replace `<NativeSelect>` with `<Input type="url">` (with placeholder `https://api.openai.com/v1` and client-side syntax validation checking `http:`/`https:`, no userinfo, query, fragment, whitespace, or backslash).
- Remove the `isHttp` disablement on `canEnterKey` so API key entry works for both `http://` and `https://`. Compare canonicalized URLs when watching `baseUrl` so minor differences (e.g. missing trailing slash or host casing) do not falsely reset `keep` to `clear`, while switching to a genuinely different endpoint still resets `keep` to `clear` with the notice.
- In `ProviderFields.vue` (when `kind === 'embeddings'`), add a `Switch` for **"Use this provider for search queries"** bound to `sendsSearchQueries`. When the owner toggles embeddings from off to on (with no previously stored embedding provider), default `sendsSearchQueries` to `true`.
- Update `ProviderSettingsForm.vue` so the Deployment-mode notice explains that deployment environment variables manage the providers (no longer referencing `AllowedBaseUrls`), and update the `Unavailable` alert accordingly.
- Update mocked E2E (`src/web/e2e/settings.spec.ts`) and stack E2E (`src/web/e2e-stack/stack/compose.e2e.yml`, `src/web/e2e-stack/owner-bootstrap.setup.ts`) to match the free-form URL input and removal of `AllowedBaseUrls` / `AllowPrivateHttp`.

## Risks / Trade-offs

- **[Risk] Cleartext API keys over `http://` or accidental misdirected URLs** → Mitigation: Violet is a single-owner self-hosted app where the authenticated owner controls the endpoint; keep `OpenAiDeepClient`'s fixed route (`/chat/completions`, `/embeddings`), no redirects, no cookies, no ambient proxies, response size limits, and endpoint-bound key encryption so keys never follow a changed URL accidentally.
- **[Risk] Data Protection key volume lost while PostgreSQL is restored** → Mitigation: Document backing up the `data-protection-keys` volume alongside PostgreSQL; if keys are lost, Violet fails closed (`status: "Blocked"`) and recovers immediately once the owner re-enters the API keys in Settings.
- **[Risk] Existing deployments or tests passing `AllowedBaseUrls` / `AllowPrivateHttp` or expecting `allowedBaseUrls` in JSON** → Mitigation: Ignore leftover `AllowedBaseUrls` / `AllowPrivateHttp` environment variables without failing startup; update all backend tests, Vitest tests, Playwright E2E tests, and READMEs in this change.
- **[Risk] Read-only containers started outside default Compose without mounting `/data/keys`** → Mitigation: `DeepProviderKeyRing` probes directory writability safely and reports `canStoreApiKeys: false` (`409` on key save) instead of crashing startup or silently using ephemeral keys.

## Migration Plan

1. Apply the new EF Core migration (`AddDeepProviderSendSearchQueries`) via `docker compose run --rm migrate` (or `dotnet ef database update`) before starting the updated API. Existing `deep_provider_settings` rows receive `embeddings_send_search_queries = false` by default.
2. Deploy with updated `deploy/app.Dockerfile` and `deploy/docker-compose.yml`, which creates and mounts the `data-protection-keys` named volume at `/data/keys` owned by UID `1654`.
3. Operators who previously configured `DeepEnrichment__OwnerSettings__AllowedBaseUrls__*` or `DeepEnrichment__OwnerSettings__AllowPrivateHttp` can remove those variables from overrides; leaving them set does not break startup.
4. Rollback: Reverting to the previous image requires re-adding `AllowedBaseUrls` / `AllowPrivateHttp` if owner mode is desired, and rolling back the migration if reverting the schema.
