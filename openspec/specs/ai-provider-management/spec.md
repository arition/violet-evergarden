# ai-provider-management Specification

## Purpose

Allows the single-owner instance to configure OpenAI-compatible vision and text embedding endpoints, encrypted API keys, and semantic search query embedding directly from the website Settings page out of the box, while preserving deployment-managed read-only precedence when operator provider settings are configured.

## Requirements

### Requirement: Owner-first management mode with deployment precedence
The system SHALL operate Deep Enrichment provider configuration in `Owner` management mode by default whenever no deployment provider settings (`DeepEnrichment:Revision`, `DeepEnrichment:Vision:*`, `DeepEnrichment:Embeddings:*`) are configured, in `Deployment` management mode when valid deployment provider settings are configured, and in `Unavailable` management mode when deployment provider settings are configured but invalid.

#### Scenario: Fresh deployment starts in Owner management mode
- **WHEN** the server starts with no deployment provider environment variables set
- **THEN** `GET /api/auth/deep-enrichment/settings` reports `management: "Owner"` and `status: "Off"`, and `PUT /api/auth/deep-enrichment/settings` accepts owner configuration without requiring any endpoint allowlist environment variable

#### Scenario: Deployment provider settings lock Settings to read-only mode
- **WHEN** valid deployment provider settings (`DeepEnrichment:Revision` and at least one deployment provider) are configured via environment variables
- **THEN** `GET /api/auth/deep-enrichment/settings` reports `management: "Deployment"` with provider origins (omitting URL path segments) and `PUT /api/auth/deep-enrichment/settings` rejects changes with `409 Conflict`

#### Scenario: Invalid deployment provider settings leave Deep Enrichment unavailable
- **WHEN** deployment provider environment variables are present but invalid (for example, missing revision or invalid dimensions)
- **THEN** `GET /api/auth/deep-enrichment/settings` reports `management: "Unavailable"` and `status: "Off"` without disrupting capture, lexical search, or local CPU inference

### Requirement: Unrestricted OpenAI-compatible endpoint URLs and credentials
The system SHALL accept any syntactically valid `http://` or `https://` API base URL for vision (`chat/completions`) and embedding (`embeddings`) providers without requiring an operator allowlist or restricting `http://` endpoints to private IP ranges, and SHALL allow optional bearer API keys on both `http://` and `https://` endpoints while preserving safe fixed-route HTTP transport defaults.

#### Scenario: Owner saves a custom HTTPS or HTTP endpoint with an API key
- **WHEN** the authenticated owner submits a valid `https://` or `http://` base URL (such as a cloud API, LAN server, Docker service name, or Tailscale address), a valid model name, and a valid bearer API key via `PUT /api/auth/deep-enrichment/settings`
- **THEN** the system canonicalizes the base URL (lowercase IDN host, default port removed, trailing slash added), persists the configuration, and sends `Authorization: Bearer <key>` on outbound requests to `<canonical-base>/chat/completions` or `<canonical-base>/embeddings`

#### Scenario: Malformed or unsafe base URLs are rejected without echoing secrets
- **WHEN** a submitted provider base URL uses a non-HTTP(S) scheme, exceeds 2,048 characters, or includes embedded credentials (`user:pass@`), a query string, a fragment, whitespace, control characters, or backslashes
- **THEN** the system rejects the save with `400 Bad Request` and returns a problem detail that never repeats submitted URLs or API keys

#### Scenario: Outbound provider transport preserves fixed routes and safety bounds
- **WHEN** the server calls a configured vision or embedding endpoint over `http://` or `https://`
- **THEN** the HTTP client targets only the fixed `chat/completions` or `embeddings` route under the canonical base URL without following redirects, sending cookies, or using ambient proxy settings, and enforces request timeouts and bounded response sizes

### Requirement: Encrypted API key storage via ASP.NET Core Data Protection
The system SHALL encrypt owner-entered provider API keys using ASP.NET Core Data Protection purpose-bound to the provider operation and canonical base URL before storing ciphertext in PostgreSQL, SHALL persist keys out of the box without manual environment plumbing, and SHALL never return stored keys in API responses, error messages, or logs.

#### Scenario: API keys are encrypted at rest and never returned
- **WHEN** the owner saves a provider with `apiKeyAction: "replace"` and a valid `apiKey`
- **THEN** PostgreSQL stores only Data Protection ciphertext (not plaintext), `GET` and `PUT /api/auth/deep-enrichment/settings` report `hasApiKey: true` without echoing the key, and background enrichment and search requests decrypt the key in memory for that endpoint

#### Scenario: Default Docker Compose and local runs support API key storage out of the box
- **WHEN** the app runs via the default Docker Compose stack (with a read-only root filesystem) or locally without setting `DeepEnrichment:OwnerSettings:KeyDirectory`
- **THEN** Data Protection persists its key ring to the mounted persistent `/data/keys` volume in Compose or the host's persistent local ASP.NET Core Data Protection key directory outside Docker, and `GET /api/auth/deep-enrichment/settings` reports `canStoreApiKeys: true`

#### Scenario: Saved key cannot follow a changed endpoint
- **WHEN** the owner changes a provider's base URL while sending `apiKeyAction: "keep"`
- **THEN** the system rejects the request with `400 Bad Request` requiring the owner to either enter a key for the new endpoint or clear it

#### Scenario: Unreadable key ring fails closed
- **WHEN** a stored provider row contains an encrypted API key that cannot be decrypted with the current Data Protection key ring (or key storage is unavailable)
- **THEN** `GET /api/auth/deep-enrichment/settings` reports `status: "Blocked"` and the server sends no provider requests until the owner saves new settings

### Requirement: Owner-controlled semantic search query embeddings
In `Owner` mode, the system SHALL persist a `sendsSearchQueries` flag with the owner's provider settings and use it to control whether hybrid search (across web search and Telegram `/search`) embeds owner search queries via the active embedding provider, while keeping `HybridSearch:AllowExternalQueryEmbeddings` as the read-only source of truth in `Deployment` mode.

#### Scenario: Owner enables search query embeddings from Settings
- **WHEN** the owner saves an active embedding provider with `sendsSearchQueries: true` in `Owner` mode
- **THEN** `GET /api/auth/deep-enrichment/settings` reports `sendsSearchQueries: true` and hybrid text searches embed queries against the active embedding provider when compatible indexed chunks exist

#### Scenario: Toggling search query embeddings does not trigger re-indexing
- **WHEN** the owner toggles `sendsSearchQueries` between `true` and `false` without changing the provider endpoint, model, dimensions, or `sendDimensions`
- **THEN** the system increments the settings revision and applies the new query behavior across replicas without incrementing the Deep Enrichment index generation or re-indexing Vault items

#### Scenario: Disabling the embedding provider turns search query embeddings off
- **WHEN** the owner disables the text embedding provider (`embeddings: null`)
- **THEN** the stored `sendsSearchQueries` value resets to `false` and `GET /api/auth/deep-enrichment/settings` reports `sendsSearchQueries: false`

#### Scenario: Deployment mode keeps search query setting read-only
- **WHEN** the server runs in `Deployment` mode
- **THEN** `sendsSearchQueries` reflects `HybridSearch:AllowExternalQueryEmbeddings` and cannot be modified through the Settings API

### Requirement: Live activation and background re-indexing
Each owner provider save SHALL atomically advance the revision in PostgreSQL and reconcile `deep_index_state` so all API replicas follow the change automatically, scheduling background Vault re-indexing only when indexing-affecting provider fields change.

#### Scenario: Changing endpoint, model, or dimensions triggers background re-indexing
- **WHEN** the owner changes a provider's base URL, model name, embedding dimensions, or `sendDimensions` flag
- **THEN** the system updates `deep_index_state` in the same transaction, advances the generation so existing Vault items are re-indexed in the background, and fences older replicas from claiming jobs or committing stale output

#### Scenario: Rotating only an API key preserves the index
- **WHEN** the owner replaces a provider's API key for the same base URL, model, and embedding parameters
- **THEN** the system saves the new encrypted key and advances the revision without incrementing the index generation or scheduling Vault re-indexing

### Requirement: Website Settings UI for free-form AI endpoint configuration
The website `/settings` AI enrichment section SHALL provide editable free-form endpoint inputs, unrestricted HTTP/HTTPS API key controls, and a semantic search query toggle in `Owner` mode, while keeping deployment-managed providers read-only.

#### Scenario: Owner configures a free-form AI endpoint and search toggle on the website
- **WHEN** the owner opens `/settings` in `Owner` mode and enables image descriptions or text embeddings
- **THEN** the form displays a URL input field accepting any `http://` or `https://` API base URL, model name input, embedding dimensions and `sendDimensions` controls (for embeddings), API key action controls (`keep`, `replace`, `clear`) available on both `http://` and `https://` endpoints, and a switch to send search queries to the embedding provider that defaults to enabled when turning text embeddings on for the first time

#### Scenario: Client validation prevents invalid submissions and clears typed keys
- **WHEN** the owner submits an invalid URL, blank model name, out-of-range dimensions, or malformed API key
- **THEN** the form displays field-level error messages, focuses the first invalid control without sending a request, and clears any typed API key from component state upon saving or navigating away

#### Scenario: Changing the endpoint URL resets a kept key choice
- **WHEN** a provider already has a saved API key (`keep` selected) and the owner edits the endpoint URL to a different canonical address
- **THEN** the form switches the API key action to `clear` and informs the owner that the saved key belonged to the previous endpoint
