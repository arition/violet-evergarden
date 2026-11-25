# Backend

Use the .NET 10 SDK. From `src/backend`:

```sh
dotnet build
dotnet test
```

`Violet.Core` has no external dependencies. `Violet.Infrastructure` holds the EF Core schema, migrations, blob storage, image processing, and capture service. `Violet.Api` hosts ASP.NET Core. The default test run exercises the API in memory and on ephemeral loopback ports, and skips the opt-in PostgreSQL tests.

ImageSharp warns if no Six Labors license key is configured for a Debug build. For Release builds, [configure a valid key](https://docs.sixlabors.com/articles/imagesharp/index.html#how-to-use-the-license-file) for `Violet.Infrastructure` before building.

## Apply migrations

Use PostgreSQL 17 with pgvector installed, such as `pgvector/pgvector:pg17`. Set `ConnectionStrings__Violet` to the intended database's Npgsql connection string (`Host=...;Port=...;Database=...;Username=...`). Supply the password separately via `PGPASSWORD` or a PostgreSQL passfile. The migration role needs permission to create tables and enable `vector` unless the extension is already enabled.

From `src/backend`:

```sh
dotnet tool restore
dotnet ef database update --project Violet.Infrastructure --startup-project Violet.Api --configuration Debug
```

The API does not apply migrations at startup. The initial migration creates an empty schema; it does not seed an owner or credentials.

To run the PostgreSQL tests, apply the migration to a fresh, disposable database first. Set `VIOLET_TEST_POSTGRES` to that database's connection string, then run `dotnet test --configuration Debug`. The tests do not apply migrations. Schema tests roll back their writes. Blob lifetime and capture tests commit and clean up their own rows, including temporary capture settings.

## Local capture API

These routes have no owner authentication yet. To exercise them locally, set `ASPNETCORE_ENVIRONMENT=Development`, `Ingestion__EnableDevelopmentEndpoints=true`, and `Ingestion__BlobRoot` to the absolute path of a trusted blob directory. Use a direct loopback Kestrel listener such as `ASPNETCORE_URLS=http://127.0.0.1:5100` and the migrated database from the previous section. Do not expose or proxy this listener. The routes require a loopback peer and loopback HTTP Host. They provide no CORS access, do not use forwarded headers to identify clients, and are not mapped outside Development or when automatic ASP.NET Core forwarded headers are enabled.

| JSON POST | Request | Success |
|---|---|---|
| `/api/ingest/preflight` | `sha256Hashes` and/or `canonicalUrls` arrays. `{}` reads the current screenshot setting. | `images` (`sha256`, `present`), `urls` (`canonicalUrl`, `present`), and `visualSnapshotsEnabled`. |
| `/api/ingest/image` | `tier`, `sha256` and/or `bytes`; optional `url`, `canonicalUrl`, `sourcePageUrl`, `referrerUrl`, and `title`. | `id`, effective `tier`, and `expiresAt` (`null` for Vault). |
| `/api/ingest/webpage` | `tier`, `url`; optional `canonicalUrl`, `referrerUrl`, `title`, `readableMarkdown`, and `images`. Vault saves supply any required missing `htmlSnapshot` and `visualSnapshot`. Each `images` entry has `sha256` and/or `bytes`, a `role` (`Primary`, `Embedded`, or `Viewport`), and optional `sourceUrl`. | Same as image capture. |

Use `Stream` or `Vault` for `tier`. Digests are lowercase SHA-256 hex. `bytes` and `visualSnapshot` are Base64 strings. For a known image, omit `bytes` and submit only its digest and capture metadata. For a new image, send the bytes; the server checks any supplied digest against them. Preflight is advisory. If an asset is gone at capture time, retry with bytes. If a stored file is corrupt or missing while its asset row remains, restore the file before retrying. A known URL does not skip a Vault save or update.

Only HTTP(S) URLs are accepted. Canonical URLs drop fragments and default ports; path and query remain part of the identity. Webpages deduplicate by canonical URL. Images deduplicate by exact asset, canonical image URL, and source page context. Send the webpage's canonical URL as `sourcePageUrl` to link the image to that page in either capture order. A Vault resave upgrades the matching Stream item in place and clears its expiry; subsequent Stream captures cannot demote it. Set `stream_ttl_days` in `system_settings` to a JSON integer from 1 to 3650 (default 30).

A Vault webpage needs a client-generated single-file HTML document unless it already has one. Clients inline resources before submitting `htmlSnapshot`. The server checks the document shape and encodes it as UTF-8; it does not sanitize the HTML or serve it. The `visual_snapshots_enabled` setting (JSON boolean, default `false`) permits client-generated full-page PNG/WebP screenshots and requires one if a Vault save is missing it. Omitting an existing snapshot retains it. Stream captures cannot carry snapshots.

Preflight accepts up to 64 hashes and 64 URLs in a 128 KiB JSON body. Captures accept up to 32 webpage images in a 64 MiB JSON body, with a 16 MiB limit per image or UTF-8 HTML document and a 32-million-pixel limit per image. Invalid inputs return `400`; stale image references or a mismatch with the current screenshot setting return `409`.

Standalone promotion with snapshot scheduling, bare-URL fetching and rendering, owner authentication, signed snapshot serving, and background enrichment jobs are implemented separately.

## Blob storage contract

Use the same trusted blob directory (normally `/data/blobs`) for every process sharing the database. Keep the directory and its shards on one filesystem. `ContentAddressedBlobStore` writes originals, WebP previews, and visual snapshots at `<first two hex>/<next two hex>/<sha256>`. HTML snapshots use the `.html.zst` suffix; their SHA-256 identifies the HTML before compression. Writes publish only complete files and leave an existing file in place after verifying it. Reads verify the decoded bytes; discard the destination if verification fails.

To add or change a database reference, start an explicit `READ COMMITTED` transaction and call `BlobReferenceStore.LockReferencesAsync` once with all digests the operation will attach. Under those locks, write blobs with the expected digests or verify the existing files in the encoding each role needs, then save and commit the metadata. The PostgreSQL locks last until the transaction ends, including when another process does the cleanup. SQL writers that bypass this contract can create references to missing files.

Commit reference removals before passing candidate digests to `DeleteIfUnreferencedAsync`. Cleanup takes the same lock in its own transaction and keeps the files if any asset row names the digest as its original or thumbnail, or if any item row names it in either snapshot column. An asset row keeps its files even without an item link. A future reaper can remove unused metadata first and retry file cleanup; a failed reference write can leave an unreferenced file because the filesystem does not roll back with PostgreSQL.
