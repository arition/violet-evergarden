using Microsoft.EntityFrameworkCore;
using Npgsql;
using Violet.Infrastructure.Persistence;
using Xunit;

namespace Violet.Tests;

/// <summary>Isolates the singleton owner and its migration history from other PostgreSQL tests.</summary>
internal sealed class OwnerBootstrapTestDatabase(string database, string schema) : IAsyncDisposable
{
    /// <summary>Schema-scoped connection string passed to each API host under test.</summary>
    internal string ConnectionString { get; } = new NpgsqlConnectionStringBuilder(database)
    {
        // Each schema has a distinct connection string. Its pool would outlive the test and exhaust PostgreSQL's slots.
        Pooling = false,
        ApplicationName = schema,
        SearchPath = $"{schema},public",
    }.ConnectionString;

    /// <summary>Creates a private schema and applies the application migrations.</summary>
    internal static async Task<OwnerBootstrapTestDatabase> CreateAsync(string? targetMigration = null)
    {
        await using var shared = PostgresTestDatabase.CreateContext();
        var fixture = new OwnerBootstrapTestDatabase(shared.Database.GetConnectionString()!, $"bootstrap_test_{Guid.NewGuid():N}");
        await fixture.ExecuteSchemaCommandAsync("CREATE SCHEMA", "", TestContext.Current.CancellationToken);
        try
        {
            await using var db = fixture.CreateContext();
            await db.Database.MigrateAsync(targetMigration, TestContext.Current.CancellationToken);
            return fixture;
        }
        catch
        {
            await fixture.DisposeAsync();
            throw;
        }
    }

    /// <summary>Observes committed state independently of the API hosts.</summary>
    internal VioletDbContext CreateContext() => new(new DbContextOptionsBuilder<VioletDbContext>()
        .UseNpgsql(ConnectionString, postgres => postgres.UseVector().MigrationsHistoryTable("__EFMigrationsHistory", schema)).Options);

    /// <summary>Waits until both racing application attempts are blocked by a database write lock.</summary>
    internal async Task WaitForBlockedWritesAsync(int count)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        await using var db = CreateContext();
        while (await db.Database.SqlQuery<int>($"""
            SELECT count(*)::int AS "Value" FROM pg_stat_activity
            WHERE datname = current_database() AND application_name = {schema} AND cardinality(pg_blocking_pids(pid)) > 0
            """).SingleAsync(timeout.Token) < count)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(20), timeout.Token);
        }
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync() => new(ExecuteSchemaCommandAsync("DROP SCHEMA", " CASCADE", CancellationToken.None));

    /// <summary>Creates or removes only the generated test schema.</summary>
    private async Task ExecuteSchemaCommandAsync(string operation, string suffix, CancellationToken cancellationToken)
    {
        await using var connection = new NpgsqlConnection(database);
        await connection.OpenAsync(cancellationToken);
        using var quoting = new NpgsqlCommandBuilder();
        await using var command = new NpgsqlCommand($"{operation} {quoting.QuoteIdentifier(schema)}{suffix}", connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }
}
