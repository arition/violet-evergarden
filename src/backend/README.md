# Backend

Use the .NET 10 SDK. From `src/backend`:

```sh
dotnet build
dotnet test
```

`Violet.Core` has no external dependencies. `Violet.Infrastructure` holds the EF Core schema, migrations, and ImageSharp dependency. `Violet.Api` hosts ASP.NET Core. The default test run boots the API in memory and skips the opt-in PostgreSQL tests.

ImageSharp warns if no Six Labors license key is configured for a Debug build. For Release builds, [configure a valid key](https://docs.sixlabors.com/articles/imagesharp/index.html#how-to-use-the-license-file) for `Violet.Infrastructure` before building.

## Apply migrations

Use PostgreSQL 17 with pgvector installed, such as `pgvector/pgvector:pg17`. Set `ConnectionStrings__Violet` to the intended database's Npgsql connection string (`Host=...;Port=...;Database=...;Username=...`). Supply the password separately via `PGPASSWORD` or a PostgreSQL passfile. The migration role needs permission to create tables and enable `vector` unless the extension is already enabled.

From `src/backend`:

```sh
dotnet tool restore
dotnet ef database update --project Violet.Infrastructure --startup-project Violet.Api --configuration Debug
```

The API does not apply migrations at startup. The initial migration creates an empty schema; it does not seed an owner or credentials.

To run the PostgreSQL tests, apply the migration to a fresh, disposable database first. Set `VIOLET_TEST_POSTGRES` to that database's connection string, then run `dotnet test --configuration Debug`. The tests roll back their writes and do not apply migrations themselves.
