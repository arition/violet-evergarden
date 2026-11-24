# Spec Delta

## Purpose

Governs the ingestion, deduplication, storage, snapshot archival, tier lifecycle (`Stream` vs `Vault`), and organization of captured webpages and images.

## ADDED Requirements

### Requirement: Unified Webpage and Image item model with linked assets
The system SHALL store captured webpages and standalone images as unified items linked to underlying media assets, preserving the source page URL, domain, capture timestamp, and parent-child associations between a webpage item and images observed or extracted on that page.

#### Scenario: Webpage item links extracted image assets
- **WHEN** a webpage is ingested along with embedded hero or article images
- **THEN** the system creates a webpage item, stores deduplicated image assets, and links each image asset to that webpage item

#### Scenario: Standalone viewport or uploaded image retains source context
- **WHEN** a standalone image is captured from a browser page or uploaded directly
- **THEN** the system creates an image item linked to the image asset and records the originating page URL and referrer when available

### Requirement: Stream and Vault storage tiers with TTL and promotion
The system SHALL classify passive captures into the `Stream` tier with a configurable rolling retention period (TTL) and classify explicit captures into the `Vault` tier with permanent retention, allowing `Stream` items to be promoted to `Vault` at any time.

#### Scenario: Expired Stream item is reaped while shared Vault assets remain intact
- **WHEN** a `Stream` item passes its configured TTL without being promoted or favorited
- **THEN** the retention reaper deletes the expired `Stream` item and removes unreferenced blobs while preserving any asset still referenced by a `Vault` or active item

#### Scenario: Promoting or explicitly re-saving a Stream item upgrades it to Vault
- **WHEN** the owner promotes a `Stream` item or explicitly saves a URL or image that already exists in `Stream`
- **THEN** the system upgrades the item's tier to `Vault`, clears its expiration TTL, and queues any missing `Vault`-level snapshots or deep enrichment

### Requirement: Content-addressed storage and preflight deduplication
The system SHALL store binary image blobs, generated thumbnails, and snapshots in content-addressed storage keyed by cryptographic hash, compute perceptual hashes (`pHash`) for images, and expose a preflight endpoint to check URLs and hashes before clients upload duplicate payloads.

#### Scenario: Preflight check prevents redundant blob upload
- **WHEN** a client submits candidate SHA-256 content hashes and canonicalized URLs to the preflight endpoint and a matching blob already exists
- **THEN** the system reports the existing blob as present so the client records the item metadata reference without re-uploading the binary bytes

#### Scenario: Thumbnail derivatives are generated on image ingestion
- **WHEN** a new image asset is stored
- **THEN** the system generates optimized preview thumbnails and stores its dimensions, MIME type, SHA-256 hash, and 64-bit perceptual hash (`pHash`)

### Requirement: Default HTML snapshot and optional visual screenshot for Vault webpages
The system SHALL store a self-contained single-file HTML snapshot by default for `Vault` webpages, and SHALL additionally store a full-page visual image snapshot when visual snapshotting is enabled in system settings.

#### Scenario: Vault webpage saved with default settings
- **WHEN** a webpage is explicitly saved to `Vault` with default snapshot settings
- **THEN** the system stores clean readable text/Markdown alongside a single-file HTML archive snapshot without requiring a visual screenshot

#### Scenario: Vault webpage saved with optional visual snapshot enabled
- **WHEN** visual image snapshotting is enabled in settings and a webpage is saved to `Vault`
- **THEN** the system stores both the single-file HTML archive snapshot and the visual image snapshot associated with that webpage item

### Requirement: Distinct manual tags, AI tags, Favorites, and Collections
The system SHALL support organizing items using Favorites, user-defined Collections/Boards, manual owner tags, and AI-generated tags, keeping AI-generated tags provenance-distinct from manual tags until explicitly accepted or added by the owner.

#### Scenario: AI enrichment adds tags without polluting manual tag list
- **WHEN** background VLM enrichment generates descriptive tags for an item
- **THEN** the system attaches those tags with AI provenance separate from manual owner tags and allows the owner to accept, remove, or filter by them

#### Scenario: Item assigned to multiple Collections
- **WHEN** the owner adds an item to one or more Collections
- **THEN** the item appears in each selected Collection without duplicating underlying storage blobs
