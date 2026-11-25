# Backend

Use the .NET 10 SDK. From `src/backend`:

```sh
dotnet build
dotnet test
```

`Violet.Core` has no external dependencies. `Violet.Infrastructure` holds the EF Core schema, migrations, blob storage, and image processing. `Violet.Api` hosts ASP.NET Core. The default test run boots the API in memory and skips the opt-in PostgreSQL tests.

ImageSharp warns if no Six Labors license key is configured for a Debug build. For Release builds, [configure a valid key](https://docs.sixlabors.com/articles/imagesharp/index.html#how-to-use-the-license-file) for `Violet.Infrastructure` before building.

## Apply migrations

Use PostgreSQL 17 with pgvector installed, such as `pgvector/pgvector:pg17`. Set `ConnectionStrings__Violet` to the intended database's Npgsql connection string (`Host=...;Port=...;Database=...;Username=...`). Supply the password separately via `PGPASSWORD` or a PostgreSQL passfile. The migration role needs permission to create tables and enable `vector` unless the extension is already enabled.

From `src/backend`:

```sh
dotnet tool restore
dotnet ef database update --project Violet.Infrastructure --startup-project Violet.Api --configuration Debug
```

The API does not apply migrations at startup. The initial migration creates an empty schema; it does not seed an owner or credentials.

To run the PostgreSQL tests, apply the migration to a fresh, disposable database first. Set `VIOLET_TEST_POSTGRES` to that database's connection string, then run `dotnet test --configuration Debug`. The tests do not apply migrations. Schema tests roll back their writes; blob lifetime tests commit and clean up their own rows.

## Blob storage contract

Use the same trusted blob directory (normally `/data/blobs`) for every process sharing the database. Keep the directory and its shards on one filesystem. `ContentAddressedBlobStore` writes originals, WebP previews, and visual snapshots at `<first two hex>/<next two hex>/<sha256>`. HTML snapshots use the `.html.zst` suffix; their SHA-256 identifies the HTML before compression. Writes publish only complete files and leave an existing file in place after verifying it. Reads verify the decoded bytes; discard the destination if verification fails.

To add or change a database reference, start an explicit `READ COMMITTED` transaction and call `BlobReferenceStore.LockReferencesAsync` once with all digests the operation will attach. Under those locks, write blobs with the expected digests or verify the existing files in the encoding each role needs, then save and commit the metadata. The PostgreSQL locks last until the transaction ends, including when another process does the cleanup. SQL writers that bypass this contract can create references to missing files.

Commit reference removals before passing candidate digests to `DeleteIfUnreferencedAsync`. Cleanup takes the same lock in its own transaction and keeps the files if any asset row names the digest as its original or thumbnail, or if any item row names it in either snapshot column. An asset row keeps its files even without an item link. A future reaper can remove unused metadata first and retry file cleanup; a failed reference write can leave an unreferenced file because the filesystem does not roll back with PostgreSQL.
