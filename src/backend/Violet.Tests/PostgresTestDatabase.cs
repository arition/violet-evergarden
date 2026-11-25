using Microsoft.EntityFrameworkCore;
using Violet.Infrastructure.Persistence;
using Xunit;

namespace Violet.Tests;

/// <summary>Opens test contexts only against an explicitly selected, migrated disposable database.</summary>
internal static class PostgresTestDatabase
{
    /// <summary>Skips the test if it has no disposable PostgreSQL connection string.</summary>
    public static VioletDbContext CreateContext()
    {
        var connectionString = Environment.GetEnvironmentVariable("VIOLET_TEST_POSTGRES");
        Assert.SkipUnless(!string.IsNullOrWhiteSpace(connectionString), "Set VIOLET_TEST_POSTGRES to a migrated, disposable PostgreSQL database.");
        var options = new DbContextOptionsBuilder<VioletDbContext>()
            .UseNpgsql(connectionString, postgres => postgres.UseVector()).Options;
        return new VioletDbContext(options);
    }
}
