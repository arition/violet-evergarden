# Tasks

## 1. Monorepo Foundation & Local Development Infrastructure

- [x] 1.1 Create the monorepo layout (`src/backend`, `src/web`, `src/extension`, `src/renderer`, `deploy/`) with root workspace configuration and `.gitignore`, and verify all directories and workspace manifests exist
- [x] 1.2 Scaffold the .NET 10 LTS solution under `src/backend` (`Violet.Core`, `Violet.Infrastructure`, `Violet.Api`, `Violet.Tests`) with EF Core, `Npgsql`, `Pgvector.EntityFrameworkCore`, and `ImageSharp`, and verify `dotnet build` and `dotnet test` succeed
- [x] 1.3 Scaffold the Vue 3 + Vite + TypeScript web app under `src/web` with `shadcn-vue`, `motion-v`, `oxlint`, and `oxfmt`, and verify `pnpm --filter web lint`, `format:check`, and `build` succeed
- [x] 1.4 Scaffold the WXT cross-browser extension under `src/extension` targeting Chrome MV3, Edge MV3, and Firefox with Vue 3, `oxlint`, and `oxfmt`, and verify builds succeed for both Chromium and Firefox targets
- [x] 1.5 Author `deploy/docker-compose.yml` (PostgreSQL 17 with `pgvector` + app service + NAS `/data/blobs` volume) and `deploy/docker-compose.renderer.yml` (optional Playwright renderer overlay) with setup documentation in `README.md`, and verify `docker compose config` validates both files cleanly

## 2. Database Schema, Content-Addressed Storage & Capture Lifecycle

- [ ] 2.1 Implement EF Core entities and initial migration for `owner_account`, `sessions`, `device_tokens`, `system_settings`, `items`, `assets`, `item_assets`, `tags`, `item_tags` (with manual vs. AI provenance), `collections`, `collection_items`, `text_embeddings`, and `enrichment_jobs` including `pgvector` and PostgreSQL `tsvector` GIN indexes, and verify migrations apply cleanly against PostgreSQL + `pgvector`
- [ ] 2.2 Implement the content-addressed blob store (`sha256` sharded directory layout, Zstandard compression for single-file HTML snapshots, reference-counted cleanup) and `ImageSharp` derivative pipeline (WebP thumbnails + 64-bit DCT `pHash`), and verify unit/integration tests cover deduplication, thumbnail generation, and `pHash` stability
- [ ] 2.3 Implement preflight deduplication (`POST /api/ingest/preflight`) and unified webpage/image ingestion endpoints (`Stream` vs. `Vault` tiers, linked parent-child `item_assets`, default single-file HTML snapshot + setting-gated visual screenshot), and verify integration tests confirm duplicate blobs are not re-uploaded and `Stream` items promote cleanly to `Vault`
- [ ] 2.4 Implement the `Stream` TTL retention reaper background worker and item curation APIs (promote to `Vault`, Favorites, Collections/Boards, manual vs. AI tag accept/remove), and verify automated tests confirm expired `Stream` items are removed while shared `Vault` assets remain intact
- [ ] 2.5 Implement the baseline server-side URL fetcher (AngleSharp/Readability + asset inlining) and optional `src/renderer` Playwright sidecar client for bare URLs, and verify tests cover both standalone fallback extraction and renderer-backed HTML/visual snapshot capture

## 3. Single-Owner Authentication & Multi-Surface Access Gateway

- [ ] 3.1 Implement single-owner bootstrap setup (environment variable seed or first-run setup API) with `Argon2id` password hashing, rate limiting, and permanent lockout of repeated setup calls, and verify integration tests cover first-run initialization and rejection of subsequent setup attempts
- [ ] 3.2 Implement `HttpOnly` cookie session login/logout, optional TOTP verification, and WebAuthn Passkey registration/assertion endpoints (`Fido2NetLib`), and verify integration tests cover password+TOTP, Passkey assertion ceremonies, and brute-force rate limiting
- [ ] 3.3 Implement browser extension Device Pairing (`pair-request`, owner approval, token exchange) and revocable `Bearer ve_pat_...` Device Token authentication middleware, and verify integration tests confirm per-device revocation immediately blocks only the revoked token
- [ ] 3.4 Implement short-lived HMAC-SHA256 signed URL generation and validation for `/api/snapshots/{id}/raw` (with restrictive sandbox CSP headers) and temporary external media links, and verify tests reject expired, tampered, or cross-resource signatures

## 4. Two-Pass Multimodal Enrichment & Hybrid Search Engine

- [ ] 4.1 Implement persistent background job queueing (`enrichment_jobs` + bounded worker channels) and SSE live event broadcasting (`/api/events/stream`) so ingestion returns immediately after lexical FTS indexing, and verify tests confirm sub-second keyword search before background passes run
- [ ] 4.2 Implement the Fast Local CPU Pass using ONNX Runtime in .NET (quantized RapidOCR text extraction into FTS + quantized SigLIP 768d image/text encoders into `assets.local_siglip_vec` with `pgvector` HNSW index), and verify tests confirm OCR extraction and natural-language visual vector retrieval run locally without external API calls
- [ ] 4.3 Implement the Deep Async Pass with configurable OpenAI-compatible Vision LLM (rich image descriptions + AI tags) and text embedding client (chunked Markdown + VLM descriptions stored in `text_embeddings` with `model_id` and dimension metadata, plus background re-indexing on model change), and verify tests using mock OpenAI-compatible endpoints cover enrichment and model-switch re-indexing
- [ ] 4.4 Implement the Hybrid Search service combining PostgreSQL FTS (`ts_rank_cd`), local SigLIP 768d text-to-image cosine search, and active `model_id` deep text embeddings via Reciprocal Rank Fusion (RRF) with `Vault` ranking boost and source-webpage linkage, and verify search relevance/fusion integration tests pass
- [ ] 4.5 Implement Image-to-Image similarity and reverse search (`GET /api/items/{id}/similar` and `POST /api/search/image` for uploaded/pasted images) combining `pHash` Hamming distance with `local_siglip_vec` cosine similarity, and verify tests confirm exact/recompressed matches rank ahead of broader visual similarity matches

## 5. Vue 3 Web Workspace

- [ ] 5.1 Build authentication, first-run bootstrap, Passkey/TOTP management, and extension device-pairing approval screens in `src/web` using `shadcn-vue` and `motion-v`, and verify component/E2E tests cover owner login and pairing approval flows
- [ ] 5.2 Build the main workspace shell with tier filters (`All`, `Vault`, `Stream`, `Favorites`), media filters (`Everything`, `Webpages`, `Images`), Collections/tags sidebar, responsive Masonry Gallery and Editorial layout toggle, and live SSE item updates, and verify UI tests and `oxlint`/`oxfmt` checks pass
- [ ] 5.3 Build the unified multimodal search bar supporting natural-language queries, clipboard image paste / drag-and-drop reverse Image-to-Image search, "Find Similar" actions, and source-webpage jump links on image hits, and verify component tests cover text and image query flows
- [ ] 5.4 Build the item detail drawer/view featuring formatted Markdown Reader View, isolated `<iframe sandbox="">` single-file HTML Snapshot viewer backed by HMAC-signed URLs, optional visual screenshot viewer, one-click `Stream` -> `Vault` promotion, and distinct manual vs. AI tag controls, and verify tests confirm the snapshot iframe omits `allow-same-origin` and renders via signed URLs
- [ ] 5.5 Build the Settings & Direct Save views (manual URL/image upload to `Vault`, `Stream` TTL config, optional `Vault` visual screenshot toggle, OpenAI-compatible VLM/embedding configuration + re-index trigger, and paired Device Token revocation), and verify tests cover settings persistence and device revocation

## 6. Cross-Browser Extension (Chrome, Edge, Firefox)

- [ ] 6.1 Implement extension pairing & settings UI, `browser.storage.local` Device Token persistence, and the bounded IndexedDB offline outbox with background flush + MV3 `alarms` retry, and verify unit tests confirm offline captures persist and flush cleanly when the server reconnects
- [ ] 6.2 Implement Mode 1 passive privacy filtering (incognito exclusion, localhost/RFC1918/auth/mail/bank defaults, global pause toggle, and per-domain `Always Stream` / `Pages Only` / `Block Domain` rules), and verify unit tests cover every filter rule and edge case
- [ ] 6.3 Implement passive content observation: SPA-aware active tab dwell tracking (default 10s) with Readability extraction and `IntersectionObserver` viewport image sweeping (>=300x300px, >=1.5s visible) with browser-context binary capture and `/api/ingest/preflight` SHA-256 deduplication, and verify automated tests cover dwell cancellation, SPA route changes, and preflight skip behavior
- [ ] 6.4 Implement explicit `Vault` capture actions: extension popup save (with live-DOM single-file HTML serializer, optional visual screenshot when enabled, and tag/note inputs) and context-menu "Save Image to Vault", and verify Chrome/Edge MV3 and Firefox builds package cleanly and pass extension test suites

## 7. Telegram Bot Worker

- [ ] 7.1 Implement the outbound long-polling Telegram bot hosted service in .NET with strict owner `UserId` allowlist middleware and bot setup documentation, and verify unit tests confirm unauthorized `UserId` updates are rejected before reaching any command or ingestion logic
- [ ] 7.2 Implement Telegram `Vault` capture handlers for bare/embedded URLs, forwarded posts, compressed photos, and uncompressed image documents (preserving original document bytes), and verify integration tests confirm each payload type creates a `Vault` item and returns inline confirmation actions
- [ ] 7.3 Implement `/search <query>`, `/similar` Image-to-Image photo/reply search, and inline callback actions (`Open Original`, signed `View Snapshot`, `Find Similar`, `Add Tag`, `Delete`), and verify integration tests cover text recall, reverse image search without duplicate ingestion, and callback execution

## 8. Container Packaging & End-to-End Verification

- [ ] 8.1 Build multi-stage Dockerfiles packaging the .NET 10 API, built Vue 3 SPA static assets, bundled quantized ONNX models (RapidOCR + SigLIP), and optional Playwright renderer sidecar, and verify container images build and boot cleanly with `docker compose up`
- [ ] 8.2 Execute end-to-end verification across the running stack—covering owner bootstrap, extension device pairing, passive `Stream` capture + promotion, explicit `Vault` HTML/visual snapshot viewing, Telegram capture + `/search` + `/similar`, and hybrid text + Image-to-Image search—and verify all capability spec scenarios pass
