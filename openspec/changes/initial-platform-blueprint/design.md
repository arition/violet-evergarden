# Design

## Context

`violet-evergarden` is a greenfield repository designed for deployment on a single-owner local NAS (typically x86 Docker Compose on constrained CPU/RAM without assuming an in-chassis GPU), while supporting optional public HTTPS exposure so browser extensions on mobile/remote laptops and the owner's browser can reach it outside the LAN. See `proposal.md` for motivation and capability specs under `specs/` for behavioral requirements.

Three constraints shape every technical boundary:
1. **High passive volume vs. NAS resource budget**: Mode 1 passive capture (`Stream`) produces 10x–100x more page and viewport image events than explicit `Vault` saves. Indexing cannot block ingestion or require paid/heavy Vision LLM calls for every passive image.
2. **Browser context superiority**: Authenticated, SPA, and hotlink-protected sites (e.g., Pixiv, X, forums) already render DOM and image bytes in the user's browser, whereas server-side fetches lack cookies and `Referer` headers. Only bare URLs sent via Telegram or Web UI require server-side fetching.
3. **Public-exposure safety without multi-tenant bloat**: Exposing a personal memory vault requires brute-force-resistant authentication, XSS-safe session handling, revocable per-extension tokens, and strict origin isolation when rendering archived third-party HTML snapshots.

## Goals / Non-Goals

**Goals:**
- Run core services in a two-container NAS footprint (`app` serving .NET 10 API + static Vue 3 SPA + background workers + ONNX inference, and `postgres` with `pgvector`), plus an optional third `renderer` sidecar container for Playwright-backed server URL snapshots.
- Achieve sub-second lexical availability on ingest, zero-API-cost local visual/OCR indexing on NAS CPU, and asynchronous OpenAI-compatible VLM + configurable text embedding enrichment without schema breakage when switching models.
- Share TypeScript tooling (`oxlint`, `oxfmt`, Vite, Vue 3) cleanly across `src/web` and `src/extension` inside a unified monorepo.

**Non-Goals:**
- Multi-user accounts, RBAC, shared workspaces, or external OIDC identity provider federation.
- Telegram inline `@bot` queries in third-party chats or multi-turn conversational RAG chat threads.
- Video/audio stream archival or full-history screen recording outside browsers and Telegram.

## Decisions

### 1. Monorepo & Deployment Topology
- **Choice**: Single repository structured as:
  ```text
  violet-evergarden/
  +-- src/
  |   +-- backend/          # .NET 10 LTS (Violet.Api, Violet.Core, Violet.Infrastructure)
  |   +-- web/              # Vue 3 + Vite + TypeScript + shadcn-vue + motion-v + oxlint + oxfmt
  |   +-- extension/        # WXT (Chrome MV3, Edge MV3, Firefox) + Vue 3 + oxlint + oxfmt
  |   +-- renderer/         # Optional Node/Playwright internal HTTP snapshot service
  +-- deploy/
      +-- docker-compose.yml           # App (.NET 10 + static SPA + ONNX models) + pgvector/pg17
      +-- docker-compose.renderer.yml  # Optional Playwright sidecar overlay
  ```
- **Rationale**: Serving the built Vue SPA directly from ASP.NET Core static files eliminates CORS configuration for web sessions, simplifies `SameSite=Lax` cookie handling, and keeps the default NAS deployment down to two containers (`app` + `postgres`) plus a bind-mounted `/data/blobs` volume.
- **Alternatives considered**: Separate Nginx/Frontend container + separate Worker container + separate Qdrant/Meilisearch containers — rejected due to unnecessary RAM overhead and operational friction on NAS hardware.

### 2. Data Model, Content-Addressed Storage, and PostgreSQL (`pgvector`)
- **Choice**: Use PostgreSQL 17 with `pgvector` as the single metadata, FTS (`tsvector` + GIN), queue, and vector HNSW store, paired with a content-addressed filesystem layout under `/data/blobs/{sha256[0..1]}/{sha256[2..3]}/{sha256}` for originals, WebP thumbnails, single-file HTML archives, and optional PNG/WebP full-page screenshots.
  ```text
  [items] (id, kind: Webpage|Image, tier: Stream|Vault, url, canonical_url, domain,
           title, readable_markdown, primary_asset_id?, html_snapshot_blob?,
           visual_snapshot_blob?, is_favorite, captured_at, expires_at?)
      |
      +--< [item_assets] (item_id, asset_id, role: Primary|Embedded|Viewport, source_url) >--+
                                                                                             |
  [assets] (id, sha256 UNIQUE, mime_type, width, height, byte_size, phash_64 BIGINT,  <------+
            ocr_text, vlm_caption?, local_siglip_vec vector(768))
  ```
- **Rationale**: Separating `items` (capture context, tier, TTL, URL) from `assets` (deduplicated binary + `pHash` + OCR + local visual vector) ensures that if an image appears on 5 pages or transitions from `Stream` to `Vault`, binary storage, OCR, and visual embeddings run once. Reference counting during `Stream` TTL reaping safely deletes orphaned blobs while preserving any asset still linked to an active or `Vault` item.
- **Alternatives considered**: SQLite (`sqlite-vec`) — workable, but PostgreSQL + `pgvector` provides concurrent background worker writes without write-lock contention, native HNSW indexes, and mature full-text ranking.

### 3. Multi-Surface Single-Owner Authentication Gateway (Option 1)
- **Choice**: Three purpose-built credential mechanisms backed by one owner identity in .NET 10:
  1. **Web SPA**: Password (`Argon2id`) + WebAuthn Passkeys (`Fido2NetLib`) + optional TOTP, issuing server-backed `HttpOnly`, `SameSite=Lax`, `Secure` (under TLS) session cookies, protected by ASP.NET Core rate limiters on auth endpoints.
  2. **Browser Extension**: Device Pairing Ceremony (`POST /api/auth/devices/pair-request` creates a short-lived pairing code -> extension opens `/pair?code=...` in the logged-in Web SPA -> owner approves -> extension exchanges code for `ve_pat_<random>` stored hashed with SHA-256 in `device_tokens`). Manual token generation is also supported.
  3. **Sandboxed Snapshots & External Links**: Short-lived HMAC-SHA256 signed query tokens (`?exp=...&sig=...` bound to `{resourceType}:{resourceId}:{exp}`) for `/api/snapshots/{id}/raw` and Telegram preview links. Archived HTML is served with `Content-Security-Policy: sandbox; default-src 'none'; img-src data: blob:; style-src 'unsafe-inline'; font-src data:` and rendered in `<iframe sandbox="">` (intentionally omitting `allow-same-origin` and `allow-scripts`).
  4. **Telegram Bot**: Outbound long-polling (`Telegram.Bot`) checking `update.Message?.From?.Id == ConfiguredOwnerTelegramUserId` (and `CallbackQuery.From.Id`) inside a central middleware before invoking any handler.
- **Rationale**: Solves cookie vs. background service-worker auth in MV3 extensions and prevents archived malicious HTML snapshots from reading cookies or executing scripts in the vault's origin.
- **Alternatives considered**: Pure JWT Bearer tokens in `localStorage` — rejected because XSS could exfiltrate owner credentials and standard `<img>` / `<iframe sandbox>` elements cannot attach `Authorization` headers.

### 4. Two-Pass Multimodal Enrichment & Three-Signal Hybrid Search
- **Choice**: Decouple fast local indexing from variable-dimension external AI models using PostgreSQL-backed background job queues (`System.Threading.Channels` + persistent `enrichment_jobs` table for crash recovery):
  ```text
  Ingest --> [Sync] Save Metadata/Blobs + Update Postgres FTS (tsvector)
                |
                +--> [Queue 1: Fast Local CPU Pass (.NET ImageSharp + ONNX Runtime)]
                |      - Generate WebP thumbnails + 64-bit DCT pHash
                |      - Run quantized RapidOCR ONNX -> append to ocr_text & FTS
                |      - Run quantized SigLIP-base ONNX vision encoder -> assets.local_siglip_vec (768d)
                |
                +--> [Queue 2: Deep Async Pass (OpenAI-compatible HTTP Client)]
                       - Triggered for Vault items (and optionally idle/promoted items)
                       - VLM chat/completions (vision) -> rich caption + AI tags (source = 'ai')
                       - Chunk webpage Markdown + VLM captions -> call Embeddings endpoint
                       - Store in `text_embeddings(id, item_id, chunk_index, model_id, dimensions, embedding halfvec/vector)`
  ```
  - **Hybrid Text Query Execution**:
    1. **Lexical**: Postgres `websearch_to_tsquery` ranked with `ts_rank_cd` across title, URL, readable text, tags, OCR, and VLM caption.
    2. **Local Visual-Semantic**: Encode query string on NAS CPU with quantized SigLIP ONNX text encoder (<20ms) and query `assets.local_siglip_vec` HNSW cosine distance.
    3. **Deep Text-Semantic**: If an embedding provider is active, embed query text and query `text_embeddings` matching the active `model_id`.
    4. **Fusion**: Merge candidate items via Reciprocal Rank Fusion ($\sum \frac{1}{k + \text{rank}_i}$, $k=60$) and apply a configurable multiplier (e.g., `1.2x`) to `Vault` tier items over `Stream`.
  - **Image-to-Image Query Execution**:
    - For an existing asset: query `pHash` Hamming distance (via `bit_count(phash_64 # query_phash) <= threshold`) + `local_siglip_vec` cosine similarity.
    - For an uploaded/pasted image or Telegram `/similar` photo: compute `pHash` + SigLIP image embedding in-memory via the Fast Local Pass pipeline without persisting a new item, then execute the combined `pHash` (exact/cropped/recompressed boost) + `local_siglip_vec` HNSW search.
- **Rationale**: Hardcoding `vector(1536)` breaks when switching between Ollama (`bge-m3` 1024d, `nomic-embed-text` 768d) and cloud APIs (`text-embedding-3-small` 1536d). Keeping `local_siglip_vec` fixed at 768d via bundled ONNX weights guarantees offline visual + Image-to-Image search, while storing deep text vectors keyed by `model_id` (using `pgvector` expression/partial HNSW indexes or dynamic rebuild on model switch) allows seamless provider changes and one-click re-indexing.
- **Alternatives considered**: Relying solely on VLM captions for image search — fails on high-volume passive `Stream` images due to API cost/latency and loses pure visual/style Image-to-Image similarity.

### 5. Browser Extension Capture Mechanics & Server URL Fallback
- **Choice**: Build with **WXT** targeting Chrome MV3, Edge MV3, and Firefox:
  - **Mode 1 Privacy Filter**: Evaluates incognito state (`tab.incognito`), built-in regex/host exclusions (`localhost`, `127.0.0.1`, RFC1918 LAN IPs unless explicitly saving, `mail.*`, common auth/banking paths), global pause state, and per-domain rules (`Always Stream`, `Pages Only`, `Block Domain`).
  - **Passive Dwell & Viewport Sweeper**: Content script tracks active tab visibility (`document.visibilityState === 'visible'` + window focus) across initial loads and SPA History transitions; after 10s active dwell, extracts readable content (`@mozilla/readability` + Markdown conversion). Simultaneously, `IntersectionObserver` tracks `<img>` elements >= 300x300 natural & rendered px visible >= 1.5s, reads blob bytes via page-context fetch/canvas fallback, hashes with `crypto.subtle.digest('SHA-256')`, calls `/api/ingest/preflight`, and writes novel payloads into an **IndexedDB outbox** flushed by the background worker.
  - **Single-File HTML & Visual Snapshots**: In the browser extension, explicit `Vault` saves inline external CSS, fonts, and images as `data:` URIs right from the live authenticated DOM (SingleFile-style serializer), and capture `tabs.captureVisibleTab` / stitched viewport screenshot when optional visual snapshots are enabled. For bare URLs sent via Telegram or Web UI, the .NET backend uses AngleSharp/SmartReader for baseline HTTP extraction + CSS/image inlining, and automatically delegates to the internal `renderer` Playwright sidecar when reachable for JS-rendered pages and visual screenshots.
- **Rationale**: Capturing DOM and image bytes inside the browser bypasses Cloudflare, hotlink blocks, and login walls for 95% of captures while keeping the Playwright container strictly optional for NAS users with tight RAM.
- **Alternatives considered**: Mandatory headless Chromium inside the main .NET container — bloats container image size by >1GB and spikes NAS memory usage even for users who mostly capture via the extension.

### 6. Vue 3 Web Workspace & Live Feedback
- **Choice**: Vue 3 Composition API + Vite + `shadcn-vue` + `motion-v` + `oxlint` + `oxfmt`, using Server-Sent Events (`/api/events/stream`) over the `HttpOnly` cookie session to push live ingestion arrivals and local/deep enrichment completion updates to the UI.
- **Rationale**: SSE works natively over HTTP/1.1 and HTTP/2 reverse proxies with cookie auth and lets newly captured extension/Telegram items animate smoothly into the Masonry Gallery (`motion-v` layout transitions) and progressively display OCR/VLM tags as background passes finish.

## Risks / Trade-offs

- **[ONNX CPU spikes during burst image scrolling]** → Bound the Fast Local Pass worker concurrency (default 1–2 threads on NAS CPU) with `ProcessPriorityClass` / thread pool limits and preflight SHA-256 deduplication so burst captures queue smoothly without starving API requests.
- **[MV3 Service Worker suspension during outbox upload]** → Persist every capture job in IndexedDB *before* network transfer and pair immediate background flush triggers with `chrome.alarms` periodic retry so suspended MV3 workers resume unfinished uploads reliably.
- **[Cross-origin canvas taint when capturing third-party CDN images in content scripts]** → Perform binary `fetch()` from the extension background/service worker with `host_permissions: ["<all_urls>"]` (which bypasses page CORS while retaining browser cache/cookies when configured) with content-script fallback.
- **[Archived single-file HTML snapshots can be large (2–15 MB each)]** → Apply HTML snapshot archival only to `Vault` items (never high-volume `Stream` pages) and compress stored `.html.zst` blobs on disk with transparent decompression when serving signed snapshot URLs.
- **[Changing external text embedding models invalidates vector comparability]** → Tag every row in `text_embeddings` with `model_id`, filter queries to only the active `model_id`, and provide an explicit background "Rebuild Text Embeddings" job in Settings while keeping FTS and local 768d SigLIP search continuously available during rebuilds.
