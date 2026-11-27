# Proposal

## Why

Webpages, articles, illustrations, diagrams, and memes encountered across daily browsing and mobile messaging are easily lost because traditional bookmark managers only save explicit links while photo galleries lack web context and passive browsing recall. Building Violet Evergarden as a self-hosted, single-owner visual and web memory system enables capturing both what is explicitly saved and what is passively seen, then recalling any webpage or image through natural-language multimodal search and visual similarity on a local NAS.

## What Changes

- Introduce a single-owner authentication and access gateway featuring built-in password + WebAuthn Passkey login (with optional TOTP), `HttpOnly` web sessions, revocable paired Device Tokens for browser extensions, HMAC-signed URLs for sandboxed HTML snapshots and external media links, and a strict Telegram `UserId` allowlist.
- Introduce a two-tier ingestion and storage lifecycle separating passive captures (`Stream`, with rolling TTL retention and one-click promotion) from explicit permanent saves (`Vault`, with single-file HTML snapshots by default and optional full-page visual screenshots), backed by content-addressed NAS blob storage, perceptual hashing (`pHash`), and preflight deduplication.
- Introduce a two-pass Level 3 multimodal indexing and hybrid search engine combining PostgreSQL full-text search, a fast local NAS CPU pass (NetVips-backed thumbnails/pHash + ONNX RapidOCR + quantized SigLIP shared text/image vectors), an asynchronous configurable OpenAI-compatible Vision LLM + text embedding pass, Reciprocal Rank Fusion (RRF), and Image-to-Image visual similarity search (`pHash` + `SigLIP`).
- Introduce a cross-browser WebExtension (Chrome, Edge, and Firefox via WXT) supporting Mode 1 passive capture (default-on with sensitive/incognito/domain blocklists, active dwell tracking, and viewport image sweeping), explicit page/image Vault capture, client-side blob capture for hotlink/cookie-protected media, and an offline IndexedDB outbox queue.
- Introduce a Telegram Bot worker operating via outbound long-polling for 1-on-1 Vault capture (URLs, photos, uncompressed image documents) and interactive recall (`/search` text queries, `/similar` image-to-image queries, and inline item actions).
- Introduce a Vue 3 single-page web application (`Vite`, `shadcn-vue`, `motion-v`, `oxlint`, `oxfmt`) offering masonry visual gallery and editorial page layouts, sandboxed HTML snapshot and reader views, hybrid text and paste/drop/click image-to-image search, Stream-to-Vault promotion, distinct manual vs. AI tags, Collections/Boards, and system/device/AI settings.
- Introduce NAS-friendly Docker Compose deployment artifacts packaging the .NET 10 LTS backend, static Vue SPA, PostgreSQL with `pgvector`, and an optional headless browser renderer sidecar for server-fetched URL snapshots.

## Capabilities

### New Capabilities
- `owner-auth`: Single-owner authentication and authorization across surfaces, including bootstrap setup, password + Passkey (WebAuthn) + optional TOTP login, `HttpOnly` session cookies, browser extension device pairing and revocable Device Tokens, HMAC-signed temporary resource URLs, and Telegram `UserId` allowlisting.
- `capture-lifecycle`: Unified `Item` and `Asset` ingestion, content-addressed blob and thumbnail storage, `Stream` (passive TTL) vs. `Vault` (permanent) tier rules, URL and perceptual-hash deduplication, preflight hash checks, single-file HTML and optional visual page snapshots, manual vs. AI tags, and Collections.
- `multimodal-search`: Two-pass enrichment and hybrid retrieval pipeline combining lexical full-text search, local ONNX OCR and SigLIP text/image embeddings, asynchronous OpenAI-compatible VLM descriptions and configurable text embeddings with `model_id` tracking, Reciprocal Rank Fusion ranking, and Image-to-Image similarity search.
- `browser-extension`: Cross-browser WXT extension (Chrome, Edge, Firefox) providing Mode 1 passive page and viewport image capture with blocklist/privacy rules, explicit page/HTML-snapshot and context-menu image Vault saves, client-side authenticated media blob capture, device token pairing, and an offline-resilient IndexedDB outbox.
- `telegram-bot`: Single-owner long-polling Telegram bot supporting direct Vault ingestion of URLs, photos, and uncompressed image documents, server-side URL extraction (with optional renderer sidecar), `/search` multimodal recall, `/similar` reverse/similar image search, and inline item management actions.
- `web-workspace`: Vue 3 web application for browsing `All`/`Vault`/`Stream`/`Favorites` across masonry and editorial layouts, hybrid text and clipboard/drag-drop/item Image-to-Image search, reader and sandboxed single-file HTML snapshot inspection, tag/collection curation, and administration of retention, AI endpoints, and paired devices.

### Modified Capabilities

## Impact

- **Repository Structure**: Establishes a greenfield monorepo layout under `src/backend` (.NET 10 LTS solution), `src/web` (Vue 3 + Vite + TypeScript + `shadcn-vue` + `motion-v` + `oxlint` + `oxfmt`), `src/extension` (WXT cross-browser extension), `src/renderer` (optional Playwright snapshot sidecar), and `deploy/` (`docker-compose.yml` and optional renderer overlay).
- **Data & Storage**: Introduces PostgreSQL with `pgvector` for relational metadata, FTS, and vector HNSW indexes alongside a local NAS bind-mounted directory for content-addressed raw images, WebP/AVIF thumbnails, and archived HTML/image page snapshots.
- **External Integrations & Runtime Dependencies**: Integrates local ONNX Runtime models (RapidOCR + quantized SigLIP) in .NET for zero-cost local CPU indexing, outbound OpenAI-compatible HTTP clients for optional/async VLM and text embeddings, WebAuthn (`Fido2NetLib`), and Telegram Bot API long-polling.
