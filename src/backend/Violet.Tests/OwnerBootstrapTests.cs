using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using Isopoh.Cryptography.Argon2;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Net.Http.Headers;
using Violet.Infrastructure.Persistence.Entities;
using Xunit;

namespace Violet.Tests;

/// <summary>Exercises both ways to initialize the owner against independent API hosts and PostgreSQL.</summary>
public sealed class OwnerBootstrapTests
{
    private const string Password = "owner-password-fixture-α";
    private const string Replacement = "replacement-password-fixture-β";
    private const string InvalidSeed = "short-fixture";
    private const string SetupToken = "39e20b890f73f4ab671a05d06c7259bb5efeca4c093d3b7443aa6a8a8cd14d1b";
    private const string TokenHeader = "X-Violet-Setup-Token";
    private const string PreviousMigration = "20261125034403_VaultSnapshotRequests";
    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    /// <summary>Default-off and direct HTTP hosts reject interactive setup before reading a body or database.</summary>
    [Theory]
    [InlineData(null, true, null)]
    [InlineData(SetupToken, false, null)]
    [InlineData(SetupToken, false, "192.0.2.15")]
    public async Task SetupRequiresExplicitActivationAndTrustedHttps(string? configuredToken, bool isHttps, string? trustedProxy)
    {
        await using var app = CreateHost(token: configuredToken, proxy: trustedProxy);
        using var client = CreateClient(app, isHttps);
        using var response = await PostSetupAsync(client, SetupToken, forwardedProto: "https");
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.False(response.Headers.Contains("Set-Cookie"));
    }

    /// <summary>Setup accepts the forwarded HTTPS scheme only from its explicitly named proxy.</summary>
    [Theory]
    [InlineData("127.0.0.1", HttpStatusCode.ServiceUnavailable)]
    [InlineData("192.0.2.15", HttpStatusCode.Forbidden)]
    public async Task OnlyConfiguredProxyCanForwardHttps(string proxy, HttpStatusCode status)
    {
        await using var app = CreateHost(proxy: proxy);
        app.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
        using var client = app.CreateClient();
        using var response = await PostSetupAsync(client, SetupToken, forwardedProto: "https");
        // Storage is deliberately not configured, so only the trusted request reaches 503.
        Assert.Equal(status, response.StatusCode);
        Assert.False(response.Headers.Contains("Set-Cookie"));
    }

    /// <summary>Ambiguous forwarding and malformed tokens fail startup without including the token.</summary>
    [Theory]
    [InlineData(SetupToken, true, "forwarded headers")]
    [InlineData("not-a-deployment-token-fixture", false, "64 hexadecimal")]
    public async Task UnsafeActivationFailsClosed(string token, bool hasAutomaticForwarding, string error)
    {
        await using var app = CreateHost(token: token, hasAutomaticForwarding: hasAutomaticForwarding);
        var failure = Assert.Throws<InvalidOperationException>(() => CreateClient(app));
        Assert.Contains(error, failure.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(token, failure.ToString(), StringComparison.Ordinal);
    }

    /// <summary>Setup creates a hashed credential and one opaque session, then stays closed even after deletion.</summary>
    [Fact]
    public async Task InteractiveSetupCreatesOwnerAndSessionAndCannotReopen()
    {
        await using var fixture = await OwnerBootstrapTestDatabase.CreateAsync();
        await using var db = fixture.CreateContext();
        await using (var app = CreateHost(fixture))
        {
            using var client = CreateClient(app);
            using var response = await PostSetupAsync(client, SetupToken);
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
            Assert.Empty(await response.Content.ReadAsByteArrayAsync(CancellationToken));
            var cookie = SetCookieHeaderValue.Parse(Assert.Single(response.Headers.GetValues("Set-Cookie")));
            Assert.Equal("__Host-violet_session", cookie.Name.Value);
            Assert.Equal("/", cookie.Path.Value);
            Assert.False(cookie.Domain.HasValue);
            Assert.True(cookie.HttpOnly);
            Assert.True(cookie.Secure);
            Assert.Equal(SameSiteMode.Lax, cookie.SameSite);
            var token = Assert.IsType<string>(cookie.Value.Value);
            var session = await db.Sessions.AsNoTracking().SingleAsync(CancellationToken);
            Assert.Equal(SHA256.HashData(Encoding.ASCII.GetBytes(token)), session.TokenHash);
            Assert.Null(session.RevokedAt);
            Assert.True(session.ExpiresAt > DateTimeOffset.UtcNow);

            var owner = await db.OwnerAccounts.AsNoTracking().SingleAsync(CancellationToken);
            AssertPasswordHash(owner, Password, Replacement);
            using var repeated = await PostSetupAsync(client, SetupToken, Replacement);
            Assert.Equal(HttpStatusCode.Forbidden, repeated.StatusCode);
            Assert.False(repeated.Headers.Contains("Set-Cookie"));
            Assert.Equal(owner.PasswordHash, await db.OwnerAccounts.Select(account => account.PasswordHash).SingleAsync(CancellationToken));
            Assert.Equal(1, await db.Sessions.CountAsync(CancellationToken));
        }

        Assert.Equal(1, await db.OwnerAccounts.ExecuteDeleteAsync(CancellationToken));
        await using var restarted = CreateHost(fixture, seed: Replacement);
        using var restartedClient = CreateClient(restarted);
        using var rejected = await PostSetupAsync(restartedClient, SetupToken, Replacement);
        Assert.Equal(HttpStatusCode.Forbidden, rejected.StatusCode);
        Assert.False(await db.OwnerAccounts.AnyAsync(CancellationToken));
        Assert.False(await db.Sessions.AnyAsync(CancellationToken));
    }

    /// <summary>Seeded startup creates no session and future seeds or HTTP setup cannot overwrite it.</summary>
    [Fact]
    public async Task EnvironmentSeedIsOneTimeAndDoesNotIssueSession()
    {
        await using var fixture = await OwnerBootstrapTestDatabase.CreateAsync();
        await using var db = fixture.CreateContext();
        await using (var app = CreateHost(fixture, seed: Password, token: null))
        {
            using var client = CreateClient(app);
            using var response = await PostSetupAsync(client, SetupToken, Replacement);
            Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        }
        var original = await db.OwnerAccounts.AsNoTracking().SingleAsync(CancellationToken);
        AssertPasswordHash(original, Password, Replacement);
        await using var restarted = CreateHost(fixture, seed: Replacement);
        using var restartedClient = CreateClient(restarted);
        using var repeated = await PostSetupAsync(restartedClient, SetupToken, Replacement);
        Assert.Equal(HttpStatusCode.Forbidden, repeated.StatusCode);
        Assert.False(repeated.Headers.Contains("Set-Cookie"));
        Assert.Equal(original.PasswordHash, await db.OwnerAccounts.Select(owner => owner.PasswordHash).SingleAsync(CancellationToken));
        Assert.False(await db.Sessions.AnyAsync(CancellationToken));
    }

    /// <summary>A bad seed does not appear in errors or consume the one-time setup slot.</summary>
    [Fact]
    public async Task InvalidSeedFailsStartupWithoutWritingCredentials()
    {
        await using var fixture = await OwnerBootstrapTestDatabase.CreateAsync();
        await using var db = fixture.CreateContext();
        await using var app = CreateHost(fixture, seed: InvalidSeed);
        var failure = Assert.Throws<InvalidOperationException>(() => CreateClient(app));
        Assert.DoesNotContain(InvalidSeed, failure.ToString(), StringComparison.Ordinal);
        Assert.False(await db.OwnerAccounts.AnyAsync(CancellationToken));
        await using var corrected = CreateHost(fixture, seed: Password);
        using var client = CreateClient(corrected);
        AssertPasswordHash(await db.OwnerAccounts.AsNoTracking().SingleAsync(CancellationToken), Password, Replacement);
    }

    /// <summary>A failure to persist the interactive session rolls back both the owner and the setup lock.</summary>
    [Fact]
    public async Task FailedSessionWriteDoesNotConsumeSetup()
    {
        await using var fixture = await OwnerBootstrapTestDatabase.CreateAsync();
        await using var db = fixture.CreateContext();
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE sessions ADD CONSTRAINT unavailable_for_setup CHECK (false)", CancellationToken);
        await using var app = CreateHost(fixture);
        using var client = CreateClient(app);
        using var failed = await PostSetupAsync(client, SetupToken);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
        Assert.False(failed.Headers.Contains("Set-Cookie"));
        Assert.False(await db.OwnerAccounts.AnyAsync(CancellationToken));

        await db.Database.ExecuteSqlRawAsync("ALTER TABLE sessions DROP CONSTRAINT unavailable_for_setup", CancellationToken);
        using var recovered = await PostSetupAsync(client, SetupToken, Replacement);
        Assert.Equal(HttpStatusCode.NoContent, recovered.StatusCode);
        AssertPasswordHash(await db.OwnerAccounts.AsNoTracking().SingleAsync(CancellationToken), Replacement, Password);
        Assert.Equal(1, await db.Sessions.CountAsync(CancellationToken));
    }

    /// <summary>Existing owner credentials are locked by migration even if the original row is later removed.</summary>
    [Fact]
    public async Task MigrationBackfillsPermanentSetupLock()
    {
        await using var fixture = await OwnerBootstrapTestDatabase.CreateAsync(PreviousMigration);
        await using var db = fixture.CreateContext();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO owner_account (id, password_hash, created_at) VALUES (1, {"legacy-hash-fixture"}, {DateTimeOffset.UtcNow})
            """, CancellationToken);
        await db.Database.MigrateAsync(CancellationToken);
        Assert.Equal(1, await db.OwnerAccounts.ExecuteDeleteAsync(CancellationToken));

        await using var app = CreateHost(fixture);
        using var client = CreateClient(app);
        using var rejected = await PostSetupAsync(client, SetupToken);
        Assert.Equal(HttpStatusCode.Forbidden, rejected.StatusCode);
        Assert.False(await db.OwnerAccounts.AnyAsync(CancellationToken));
    }

    /// <summary>Bad inputs are rejected without credentials and forwarded client IP values do not partition quotas.</summary>
    [Fact]
    public async Task SetupBoundsInputsAndThrottlesAttempts()
    {
        await using var fixture = await OwnerBootstrapTestDatabase.CreateAsync();
        await using var app = CreateHost(fixture);
        using var client = CreateClient(app);
        for (var attempt = 1; attempt <= 6; attempt++)
        {
            using var response = await PostSetupAsync(client, new string('1', 64), forwardedFor: $"192.0.2.{attempt}");
            Assert.Equal(attempt < 6 ? HttpStatusCode.Forbidden : HttpStatusCode.TooManyRequests, response.StatusCode);
        }

        using var tooLarge = await PostSetupAsync(client, SetupToken, new string('a', 9000));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, tooLarge.StatusCode);
        using var tooLong = await PostSetupAsync(client, SetupToken, new string('α', 513));
        Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);
        for (var attempt = 3; attempt <= 6; attempt++)
        {
            using var response = await PostSetupAsync(client, SetupToken, InvalidSeed, forwardedFor: $"192.0.2.{attempt}");
            Assert.Equal(attempt < 6 ? HttpStatusCode.BadRequest : HttpStatusCode.TooManyRequests, response.StatusCode);
            Assert.False(response.Headers.Contains("Set-Cookie"));
            Assert.DoesNotContain(InvalidSeed, await response.Content.ReadAsStringAsync(CancellationToken), StringComparison.Ordinal);
            if (attempt == 6)
            {
                Assert.True(response.Headers.RetryAfter?.Delta > TimeSpan.Zero);
            }
        }
        await using var db = fixture.CreateContext();
        Assert.False(await db.OwnerAccounts.AnyAsync(CancellationToken));
        Assert.False(await db.Sessions.AnyAsync(CancellationToken));
    }

    /// <summary>Two HTTP hosts contending for the same database get exactly one success and one rejection.</summary>
    [Fact]
    public async Task ConcurrentSetupRequestsCannotBothSucceed()
    {
        await using var fixture = await OwnerBootstrapTestDatabase.CreateAsync();
        await using var db = fixture.CreateContext();
        await using var first = CreateHost(fixture);
        await using var second = CreateHost(fixture);
        using var firstClient = CreateClient(first);
        using var secondClient = CreateClient(second);

        await using var hold = await db.Database.BeginTransactionAsync(CancellationToken);
        // Block the winner after it claims owner_bootstrap_completion so the loser queues behind that row lock.
        await db.Database.ExecuteSqlRawAsync("LOCK TABLE owner_account IN SHARE MODE", CancellationToken);
        var winner = PostSetupAsync(firstClient, SetupToken);
        await fixture.WaitForBlockedWritesAsync(1);
        var loser = PostSetupAsync(secondClient, SetupToken, Replacement);
        await fixture.WaitForBlockedWritesAsync(2);
        await hold.CommitAsync(CancellationToken);

        using var accepted = await winner;
        using var rejected = await loser;
        Assert.Equal(HttpStatusCode.NoContent, accepted.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, rejected.StatusCode);
        Assert.False(rejected.Headers.Contains("Set-Cookie"));
        AssertPasswordHash(await db.OwnerAccounts.AsNoTracking().SingleAsync(CancellationToken), Password, Replacement);
        Assert.Equal(1, await db.Sessions.CountAsync(CancellationToken));
    }

    /// <summary>Startup seed and HTTP setup serialize when both race on an empty database.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SeedAndInteractiveSetupShareTheSameSingleOwnerSlot(bool shouldSeedFirst)
    {
        await using var fixture = await OwnerBootstrapTestDatabase.CreateAsync();
        await using var db = fixture.CreateContext();
        await using var api = CreateHost(fixture);
        await using var seeder = CreateHost(fixture, seed: Password);
        using var apiClient = CreateClient(api);

        await using var hold = await db.Database.BeginTransactionAsync(CancellationToken);
        // Block the first attempt after it claims owner_bootstrap_completion so the second attempt queues behind it.
        await db.Database.ExecuteSqlRawAsync("LOCK TABLE owner_account IN SHARE MODE", CancellationToken);
        Task<HttpClient>? seed = null;
        Task<HttpResponseMessage>? setup = null;
        if (shouldSeedFirst)
        {
            seed = Task.Run(() => CreateClient(seeder), CancellationToken);
        }
        else
        {
            setup = PostSetupAsync(apiClient, SetupToken, Replacement);
        }
        await fixture.WaitForBlockedWritesAsync(1);
        seed ??= Task.Run(() => CreateClient(seeder), CancellationToken);
        setup ??= PostSetupAsync(apiClient, SetupToken, Replacement);
        await fixture.WaitForBlockedWritesAsync(2);
        await hold.CommitAsync(CancellationToken);

        using var seededClient = await seed;
        using var response = await setup;
        Assert.Equal(shouldSeedFirst ? HttpStatusCode.Forbidden : HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal(!shouldSeedFirst, response.Headers.Contains("Set-Cookie"));
        AssertPasswordHash(await db.OwnerAccounts.AsNoTracking().SingleAsync(CancellationToken),
            shouldSeedFirst ? Password : Replacement, shouldSeedFirst ? Replacement : Password);
        Assert.Equal(shouldSeedFirst ? 0 : 1, await db.Sessions.CountAsync(CancellationToken));
    }

    /// <summary>Starts the production entry point with only the test's deployment settings.</summary>
    private static WebApplicationFactory<Program> CreateHost(OwnerBootstrapTestDatabase? fixture = null, string? seed = null,
        string? token = SetupToken, string? proxy = null, bool hasAutomaticForwarding = false) => new WebApplicationFactory<Program>()
        .WithWebHostBuilder(builder => builder.UseEnvironment("Production").ConfigureAppConfiguration((_, configuration) =>
            configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Violet"] = fixture?.ConnectionString,
                ["OwnerBootstrap:Password"] = seed,
                ["OwnerBootstrap:SetupToken"] = token,
                ["OwnerBootstrap:TrustedProxy"] = proxy,
                ["ForwardedHeaders_Enabled"] = hasAutomaticForwarding ? "true" : "false",
                ["Retention:Enabled"] = "false",
            })));

    /// <summary>Sets the incoming transport scheme in the in-memory test host.</summary>
    private static HttpClient CreateClient(WebApplicationFactory<Program> app, bool isHttps = true) => app.CreateClient(
        new WebApplicationFactoryClientOptions { BaseAddress = new Uri(isHttps ? "https://violet.test" : "http://violet.test"), HandleCookies = false });

    /// <summary>Posts a setup attempt without exposing the fixture token in the URL.</summary>
    private static async Task<HttpResponseMessage> PostSetupAsync(HttpClient client, string token, string password = Password,
        string? forwardedProto = null, string? forwardedFor = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/setup") { Content = JsonContent.Create(new { password }) };
        request.Headers.Add(TokenHeader, token);
        if (forwardedProto is not null)
        {
            request.Headers.Add("X-Forwarded-Proto", forwardedProto);
        }
        if (forwardedFor is not null)
        {
            request.Headers.Add("X-Forwarded-For", forwardedFor);
        }
        return await client.SendAsync(request, CancellationToken);
    }

    /// <summary>Verifies that only the setup winner's password matches the stored Argon2id hash.</summary>
    private static void AssertPasswordHash(OwnerAccount owner, string accepted, string rejected)
    {
        Assert.StartsWith("$argon2id$v=19$", owner.PasswordHash, StringComparison.Ordinal);
        Assert.True(Argon2.Verify(owner.PasswordHash, accepted));
        Assert.False(Argon2.Verify(owner.PasswordHash, rejected));
    }
}
