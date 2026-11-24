# Spec Delta

## Purpose

Defines the Vue 3 web workspace for browsing `Stream` and `Vault` items, executing multimodal text and Image-to-Image searches, viewing reader and sandboxed HTML snapshots, curating tags and Collections, and managing system settings.

## ADDED Requirements

### Requirement: Tiered browsing across Masonry Gallery and Editorial views
The web workspace SHALL provide filtered views across tiers (`All`, `Vault`, `Stream`, `Favorites`) and media types (`Everything`, `Webpages`, `Images`), allowing the owner to switch between a visual Masonry Gallery layout and an Editorial Cards/List layout with smooth state transitions.

#### Scenario: Switching between Masonry Gallery and Editorial view
- **WHEN** the owner filters by `Stream` or `Vault` and toggles between Masonry Gallery and Editorial layout
- **THEN** the workspace renders responsive image aspect-ratio masonry tiles or article summary cards matching the active tier and media filters

### Requirement: Unified multimodal text and Image-to-Image search bar
The web workspace SHALL let the owner search by natural-language text, by pasting or dragging-and-dropping an image into the search bar, or by clicking "Find Similar" on any displayed image, showing match context and linking image hits to their source webpages.

#### Scenario: Pasting a clipboard image executes reverse Image-to-Image search
- **WHEN** the owner pastes or drops an image into the search bar
- **THEN** the workspace uploads the query image to the Image-to-Image search endpoint and displays near-duplicate and visually similar items alongside links to the webpages where they were captured

#### Scenario: Clicking source webpage from an image search hit
- **WHEN** the owner clicks the source webpage badge on an image result linked to a captured webpage item
- **THEN** the workspace navigates directly to the parent webpage item detail view

### Requirement: Clean Reader View and isolated HTML snapshot viewer
The web workspace SHALL display captured webpages with both a formatted Reader View (rendered from extracted Markdown/text) and a single-file HTML Snapshot viewer rendered inside an isolated `<iframe sandbox>` loaded via a short-lived HMAC-signed URL, plus the optional visual screenshot when available.

#### Scenario: Viewing a Vault HTML snapshot safely
- **WHEN** the owner opens a `Vault` webpage item and selects the HTML Snapshot tab
- **THEN** the workspace loads the archived single-file HTML inside a sandboxed `<iframe>` without `allow-same-origin` using a short-lived signed URL so archived scripts or styles cannot access the owner's session

### Requirement: Stream promotion, distinct tag management, and Collections curation
The web workspace SHALL provide one-click promotion of `Stream` items to `Vault`, direct upload/URL save into `Vault`, Collection/Board assignment, and visually distinct badges and controls for manual owner tags versus AI-generated tags.

#### Scenario: Promoting a Stream item and accepting an AI tag
- **WHEN** the owner clicks "Promote to Vault" on a `Stream` item and clicks "Accept" on one of its AI-generated tags
- **THEN** the item moves permanently into `Vault` without an expiration timer and the accepted tag converts into a manual owner tag

### Requirement: Administration of snapshots, retention, AI endpoints, and paired devices
The web workspace SHALL provide a settings interface for the owner to configure `Stream` TTL retention, toggle optional visual screenshots for `Vault` pages, configure OpenAI-compatible VLM and text embedding endpoints and trigger embedding re-indexing, manage Passkeys/TOTP, and pair or revoke browser extension Device Tokens.

#### Scenario: Enabling optional visual snapshots and revoking a paired extension
- **WHEN** the owner enables optional `Vault` visual screenshots and revokes an existing browser extension Device Token in Settings
- **THEN** subsequent `Vault` page saves include visual screenshots and the revoked extension token can no longer authenticate API requests
