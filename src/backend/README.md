# Backend

Use the .NET 10 SDK. From `src/backend`:

```sh
dotnet build
dotnet test
```

`Violet.Core` has no external dependencies. `Violet.Infrastructure` references it and holds the EF Core, Npgsql, pgvector, and ImageSharp dependencies. `Violet.Api` hosts ASP.NET Core, and `Violet.Tests` starts that host in memory. These commands do not need a database or other services.

ImageSharp warns if no Six Labors license key is configured for a Debug build. For Release builds, [configure a valid key](https://docs.sixlabors.com/articles/imagesharp/index.html#how-to-use-the-license-file) for `Violet.Infrastructure` before building.
