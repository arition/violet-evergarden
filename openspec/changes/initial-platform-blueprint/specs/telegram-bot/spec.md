# Spec Delta

## Purpose

Enables direct 1-on-1 Vault capture of links and media plus text and Image-to-Image search recall through a long-polling single-owner Telegram bot.

## ADDED Requirements

### Requirement: Outbound long-polling bot runtime
The Telegram bot worker SHALL connect to the Telegram Bot API via outbound long-polling by default so a local NAS behind NAT requires no publicly exposed inbound webhook port.

#### Scenario: Bot receives updates behind NAT without inbound ports
- **WHEN** the backend starts with a valid Telegram bot token and owner `UserId` configured
- **THEN** the bot worker polls Telegram updates over outbound HTTPS and processes owner commands without requiring webhook ingress

### Requirement: Direct Vault ingestion for URLs, photos, and image documents
The Telegram bot SHALL save URLs, forwarded messages containing URLs or media, compressed Telegram photos, and uncompressed image documents sent by the owner directly into the `Vault` tier, preserving original uncompressed bytes when sent as a document.

#### Scenario: Owner sends an uncompressed image document to the bot
- **WHEN** the authorized owner sends or forwards an image file as a Telegram document
- **THEN** the bot downloads the original uncompressed file bytes, ingests the asset into `Vault`, and replies with a confirmation and quick-action buttons

#### Scenario: Owner sends a URL for server-side Vault capture
- **WHEN** the authorized owner sends a message containing a URL to the bot
- **THEN** the backend fetches readable content and generates a single-file HTML snapshot (plus optional visual screenshot when enabled via the renderer or fallback fetcher), stores the item in `Vault`, and confirms capture

### Requirement: Multimodal text search and recall in Telegram
The Telegram bot SHALL execute hybrid multimodal searches via `/search <query>` and return ranked webpage and image results with previews, source URLs, and inline actions.

#### Scenario: Owner runs a `/search` query in Telegram
- **WHEN** the owner sends `/search <query>` to the bot
- **THEN** the bot queries the hybrid search engine and returns top matching webpages and images with inline buttons to open the original URL, open a signed snapshot link, find similar images, add tags, or delete

### Requirement: Image-to-Image search in Telegram
The Telegram bot SHALL support Image-to-Image visual recall both by replying `/similar` (or sending a photo with `/similar` caption) to run reverse image search without saving duplicates and via an inline "Find Similar" callback button on image search results.

#### Scenario: Owner searches visually using `/similar` with a photo
- **WHEN** the owner sends a photo captioned `/similar` or replies `/similar` to an image message in chat
- **THEN** the bot runs `pHash` + visual-semantic Image-to-Image search and replies with matching stored images and their originating webpage links

#### Scenario: Owner taps Find Similar on a bot result
- **WHEN** the owner taps the "Find Similar" inline button on an image item returned by the bot
- **THEN** the bot returns visually similar items from the library using that image's stored visual vector
