# Spec Delta

## Purpose

Delivers cross-browser passive `Stream` observation and explicit `Vault` webpage and image capture across Chrome, Edge, and Firefox with privacy controls and offline queueing.

## ADDED Requirements

### Requirement: Cross-browser support for Chrome, Edge, and Firefox
The browser extension SHALL build from a shared codebase targeting Chromium Manifest V3 (Chrome and Edge) and Firefox WebExtensions, authenticating against the server using a paired or manually configured Device Token.

#### Scenario: Extension pairs and authenticates across supported browsers
- **WHEN** the owner installs the extension in Chrome, Edge, or Firefox and completes the server pairing ceremony
- **THEN** the extension stores its scoped Device Token in local extension storage and authenticates subsequent preflight and ingestion requests

### Requirement: Mode 1 default-on passive capture with privacy blocklist and domain controls
The browser extension SHALL operate in Mode 1 passive capture by default—excluding private/incognito windows, built-in sensitive patterns (localhost, private LAN IPs, authentication/login pages, banking, webmail), and owner-muted domains—while providing a global pause toggle and per-domain rules (`Always Stream`, `Pages Only`, `Block Domain`).

#### Scenario: Incognito or blocklisted page is never passively captured
- **WHEN** the owner browses in an incognito/private window or visits a URL matching a built-in sensitive pattern or `Block Domain` rule
- **THEN** the extension suppresses all passive page and image capture for that tab

#### Scenario: Per-domain Pages Only rule suppresses passive image sweeping
- **WHEN** the owner configures a domain as `Pages Only` and scrolls past large images on that domain
- **THEN** the extension captures readable page content after the dwell threshold without passively capturing viewport images

### Requirement: Passive webpage dwell and SPA navigation capture
The browser extension SHALL passively capture readable page content, metadata, and canonical URL into `Stream` once a qualifying tab accumulates the configured active dwell time (default 10 seconds), including client-side SPA route transitions via History API changes.

#### Scenario: Qualifying article read triggers passive Stream capture
- **WHEN** the owner actively views a non-blocklisted webpage for at least the configured dwell threshold
- **THEN** the extension extracts clean readable content and page metadata and queues a `Stream` webpage item

#### Scenario: Quick tab bounce below dwell threshold is ignored
- **WHEN** the owner closes or navigates away from a tab before reaching the active dwell threshold
- **THEN** the extension discards the pending passive page timer without queueing a `Stream` capture

### Requirement: Passive viewport media sweeping with client-side blob capture
The browser extension SHALL passively observe images in qualifying pages and capture images that meet minimum natural and rendered dimensions (default 300x300 pixels) and viewport visibility duration (default 1.5 seconds), reading binary image bytes inside the browser context so cookie- and referer-protected media are preserved.

#### Scenario: Hotlink-protected image scrolled in viewport is captured intact
- **WHEN** an image meeting size and visibility thresholds is viewed on a site requiring session cookies or `Referer` headers
- **THEN** the extension captures the image bytes directly from the browser context, runs preflight hash deduplication, and queues the new image for `Stream` ingestion

### Requirement: Explicit Vault capture for webpages and context-menu images
The browser extension SHALL let the owner explicitly save the current webpage (including readable content, default single-file HTML snapshot, optional visual screenshot when enabled, and optional tags/notes) or right-click save individual images directly into `Vault`.

#### Scenario: One-click extension popup saves webpage with HTML snapshot to Vault
- **WHEN** the owner clicks "Save to Vault" in the extension popup on any webpage
- **THEN** the extension bundles a self-contained single-file HTML snapshot (plus visual screenshot if enabled) and queues a `Vault` webpage capture even if the domain is muted for passive capture

#### Scenario: Right-clicking an image saves it to Vault with page context
- **WHEN** the owner selects "Save Image to Vault" from the browser context menu on an image
- **THEN** the extension captures the image bytes along with the current page URL and title and queues it into `Vault`

### Requirement: Offline-resilient IndexedDB outbox queue
The browser extension SHALL persist pending `Stream` and `Vault` capture payloads in a bounded local IndexedDB outbox when the NAS server is unreachable and automatically flush queued items with backoff once connectivity resumes.

#### Scenario: Captures made while NAS is unreachable sync upon reconnection
- **WHEN** the owner captures pages or images while disconnected from the NAS and later reconnects
- **THEN** the extension retains the captures in its IndexedDB outbox and uploads them in order once the server responds
