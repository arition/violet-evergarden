# Spec Delta

## Purpose

Provides two-stage multimodal indexing, hybrid text-and-visual search with Reciprocal Rank Fusion, and Image-to-Image visual similarity retrieval across webpages and images.

## ADDED Requirements

### Requirement: Immediate lexical indexing upon ingestion
The system SHALL index webpage titles, canonical URLs, domains, readable text/Markdown, notes, and tags for full-text lexical search immediately upon ingestion so newly captured items become searchable before background AI passes complete.

#### Scenario: Newly ingested item is searchable immediately by keyword
- **WHEN** a webpage or image item is ingested while background AI queues are busy or offline
- **THEN** a keyword search matching its title, URL, or extracted readable text returns the item immediately

### Requirement: Fast local CPU pass for OCR and visual-semantic embeddings
The system SHALL execute a local CPU enrichment pass on every ingested image asset—across both `Stream` and `Vault`—to extract embedded text via local OCR and generate a fixed-dimension shared text-image multimodal vector without requiring external API calls.

#### Scenario: Passive Stream image becomes searchable by visual concept and OCR text locally
- **WHEN** a screenshot or illustration is captured into `Stream` with external VLM APIs disabled or unreachable
- **THEN** the local pass indexes any OCR text into full-text search and stores a local visual-semantic vector enabling natural-language visual search

### Requirement: Asynchronous deep VLM description and configurable text embeddings
The system SHALL asynchronously enrich eligible items via configurable OpenAI-compatible Vision LLM and text embedding endpoints—generating rich visual descriptions, AI tags, and chunked text embeddings tagged with `model_id` and vector dimension—and SHALL support re-indexing when the configured embedding model changes.

#### Scenario: Vault image receives rich VLM caption and deep text embedding
- **WHEN** a `Vault` image is processed by the deep enrichment worker with an active VLM and text embedding endpoint
- **THEN** the worker stores the VLM-generated description and AI tags, updates full-text search, and indexes text embeddings tagged with the active `model_id`

#### Scenario: Switching text embedding provider triggers clean re-indexable state
- **WHEN** the owner changes the configured text embedding model or vector dimension in settings and triggers re-indexing
- **THEN** the system re-embeds stored webpage chunks and VLM descriptions under the new `model_id` without corrupting local visual vectors or lexical search

### Requirement: Hybrid search with Reciprocal Rank Fusion and Vault ranking boost
The system SHALL execute natural-language queries across lexical full-text search, local shared text-image vectors, and active deep text embeddings, fusing candidate rankings via Reciprocal Rank Fusion (RRF) with a ranking boost for `Vault` items over `Stream` items.

#### Scenario: Multimodal text query retrieves both webpages and uncaptioned images
- **WHEN** the owner searches a natural-language query such as a concept or visual description
- **THEN** the system fuses lexical matches, local visual-semantic matches, and deep text-embedding matches into a single ranked result list prioritizing `Vault` items on ties

#### Scenario: Image search result links back to source webpage context
- **WHEN** a search query matches an image asset linked to a captured webpage or originating URL
- **THEN** the search result exposes both the matched image preview and a direct reference to its source webpage item or URL

### Requirement: Image-to-Image visual similarity and reverse duplicate search
The system SHALL support Image-to-Image search from either an existing stored image ID or an uploaded/pasted query image by combining perceptual hash (`pHash`) near-duplicate matching with local visual-semantic vector cosine similarity.

#### Scenario: Find similar images from an existing library image
- **WHEN** the owner triggers "Find Similar" on an existing image item
- **THEN** the system queries its visual-semantic vector index and returns visually and conceptually similar images filtered by the active tier or media filter

#### Scenario: Reverse search with an uploaded or pasted image finds exact and visually similar hits
- **WHEN** the owner uploads or pastes an external or cropped/re-compressed image as a search query
- **THEN** the system ranks exact or near-duplicate `pHash` matches first followed by visually similar vector matches, including each match's source webpage context
