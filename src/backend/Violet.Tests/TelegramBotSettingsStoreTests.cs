using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Violet.Api;
using Violet.Infrastructure.Persistence;
using Xunit;
using static Violet.Tests.OwnerAuthTestHost;

namespace Violet.Tests;

/// <summary>Exercises Telegram bot settings through the production HTTP client and an isolated PostgreSQL schema.</summary>
public sealed class TelegramBotSettingsStoreTests
{
    internal const string Token = "123456789:synthetic-token";
    internal const string RotatedToken = "123456789:replacement-token";
    internal const string OtherBotToken = "987654321:other-token";
    private const string OwnerId = "4294967301";
    private const string CustomApiBaseUrl = "http://bot-api.test:8081";

    /// <summary>Any deployment credential locks website mutations, even when the deployment configuration cannot poll.</summary>
    [Theory]
    [InlineData(Token, OwnerId, false, true)]
    [InlineData(Token, null, false, false)]
    [InlineData(null, OwnerId, false, false)]
    [InlineData("malformed", OwnerId, false, false)]
    [InlineData(Token, "4503599627370496", false, false)]
    [InlineData(Token, OwnerId, true, false)]
    [InlineData(null, OwnerId, true, false)]
    [InlineData(Token, null, true, false)]
    public async Task DeploymentSettingsAreReadOnly(string? token, string? ownerUserId, bool hasOwnerKeyDirectory, bool isUsable)
    {
        using var keys = new KeyDirectory();
        using var botApi = new FakeBotApi();
        using var services = CreateServices(botApi, keyDirectory: hasOwnerKeyDirectory ? keys.Path : null, token: token, ownerUserId: ownerUserId);
        using var scope = services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<TelegramBotSettingsStore>();
        var cancellationToken = TestCancellation;

        var snapshot = await store.ReadAsync(cancellationToken);

        Assert.Equal(hasOwnerKeyDirectory ? TelegramBotManagement.Unavailable : TelegramBotManagement.Deployment, snapshot.View.Management);
        Assert.Equal(isUsable ? TelegramBotStatus.Running : TelegramBotStatus.Blocked, snapshot.View.Status);
        Assert.Equal(isUsable ? Token : null, snapshot.Token);
        Assert.Equal(isUsable ? 4294967301L : null, snapshot.OwnerUserId);
        Assert.False(snapshot.View.CanStoreBotToken);
        Assert.DoesNotContain(Token, JsonSerializer.Serialize(snapshot.View));
        await AssertConflictAsync(() => store.SaveTokenAsync(OtherBotToken, cancellationToken));
        await AssertConflictAsync(() => store.RemoveTokenAsync(cancellationToken));
        await AssertConflictAsync(() => store.StartPairingAsync(cancellationToken));
        await AssertConflictAsync(() => store.CancelPairingAsync(cancellationToken));
        await AssertConflictAsync(() => store.UnpairOwnerAsync(cancellationToken));
        Assert.False(await store.TryConsumePairingAsync(AuthTokens.Create().Token, 42, "Other", cancellationToken));
        Assert.Empty(botApi.Requests);
    }

    /// <summary>Invalid Bot API base URLs block both management modes without sending a token or falling back to api.telegram.org.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("ftp://bot-api.test")]
    [InlineData("https://bot-api.test/path")]
    [InlineData("http://bot-api.test/path/..")]
    [InlineData("https://user:pass@bot-api.test")]
    [InlineData("http://bot-api.test?query")]
    [InlineData("https://bot-api.test/#fragment")]
    public async Task InvalidOriginBlocksBothSources(string apiBaseUrl)
    {
        using var keys = new KeyDirectory();
        using var botApi = new FakeBotApi();
        using var deployedServices = CreateServices(botApi, token: Token, ownerUserId: OwnerId, apiBaseUrl: apiBaseUrl);
        using var deployedScope = deployedServices.CreateScope();
        var deploymentSnapshot = await deployedScope.ServiceProvider.GetRequiredService<TelegramBotSettingsStore>().ReadAsync(TestCancellation);
        Assert.Equal(TelegramBotManagement.Deployment, deploymentSnapshot.View.Management);
        Assert.Equal(TelegramBotStatus.Blocked, deploymentSnapshot.View.Status);
        Assert.Null(deploymentSnapshot.Token);

        using var ownerServices = CreateServices(botApi, keyDirectory: keys.Path, apiBaseUrl: apiBaseUrl);
        using var ownerScope = ownerServices.CreateScope();
        var store = ownerScope.ServiceProvider.GetRequiredService<TelegramBotSettingsStore>();
        await AssertConflictAsync(() => store.SaveTokenAsync(Token, TestCancellation));
        Assert.Empty(botApi.Requests);
    }

    /// <summary>Rejected tokens and transport errors return safe fixed messages even when Telegram echoes the submitted token.</summary>
    [Theory]
    [InlineData(null, "", 400, 0)]
    [InlineData("0:invalid", "", 400, 0)]
    [InlineData("123:unsafe/path", "", 400, 0)]
    [InlineData("123\0:bad", "", 400, 0)]
    [InlineData("123:", "", 400, 0)]
    [InlineData(Token, "unauthorized", 400, 1)]
    [InlineData(Token, "notfound", 400, 2)]
    [InlineData(Token, "webhook", 409, 2)]
    [InlineData(Token, "network", 503, 1)]
    [InlineData(Token, "timeout", 503, 1)]
    [InlineData(Token, "malformed", 503, 2)]
    public async Task RefusedTokensNeverReachStorage(string? token, string failure, int expectedStatusCode, int expectedRequestCount)
    {
        using var keys = new KeyDirectory();
        using var botApi = new FakeBotApi { Failure = failure };
        using var services = CreateServices(botApi, keyDirectory: keys.Path, apiBaseUrl: CustomApiBaseUrl + "/");
        using var scope = services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<TelegramBotSettingsStore>();

        var error = await Assert.ThrowsAsync<TelegramBotSettingsRejectedException>(() => store.SaveTokenAsync(token, TestCancellation));

        Assert.Equal(expectedStatusCode, error.StatusCode);
        Assert.Null(error.InnerException);
        Assert.DoesNotContain(Token, error.ToString());
        if (token is not null)
        {
            Assert.DoesNotContain(token, error.Message);
        }
        if (failure == "webhook")
        {
            Assert.Contains("active webhook", error.Message);
        }
        string[] methods = ["getMe", "getWebhookInfo"];
        Assert.Equal(methods.Take(expectedRequestCount).Select(method => new Uri($"{CustomApiBaseUrl}/bot{Token}/{method}")), botApi.Requests);
        Assert.Empty(Directory.EnumerateFiles(keys.Path));
    }

    /// <summary>Owner mode stays readable without a key directory, while saves and pairing fail before network access.</summary>
    [Fact]
    public async Task MissingKeysDisableOwnerStorage()
    {
        await using var database = await OwnerBootstrapTestDatabase.CreateAsync();
        using var botApi = new FakeBotApi();
        using var services = CreateServices(botApi, database);
        using var scope = services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<TelegramBotSettingsStore>();

        var initialView = (await store.ReadAsync(TestCancellation)).View;

        Assert.Equal(TelegramBotManagement.Owner, initialView.Management);
        Assert.Equal(TelegramBotStatus.Off, initialView.Status);
        Assert.False(initialView.CanStoreBotToken);
        Assert.False(initialView.HasBotToken);
        Assert.False(initialView.SignedLinksEnabled);
        await AssertConflictAsync(() => store.SaveTokenAsync(Token, TestCancellation));
        await AssertConflictAsync(() => store.StartPairingAsync(TestCancellation));
        Assert.Empty(botApi.Requests);
    }

    /// <summary>Rotating a token preserves the paired owner only for the same bot ID, and a failed save leaves the stored revision intact.</summary>
    [Fact]
    public async Task RotationSwitchAndRemovalRespectBotIdentity()
    {
        await using var database = await OwnerBootstrapTestDatabase.CreateAsync();
        using var keys = new KeyDirectory();
        using var botApi = new FakeBotApi();
        using var services = CreateServices(botApi, database, keys.Path, hasSignedLinks: true);
        using var scope = services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<TelegramBotSettingsStore>();
        var keyRing = services.GetRequiredService<ITelegramBotKeyRing>();
        await using var db = database.CreateContext();
        var cancellationToken = TestCancellation;

        await store.SaveTokenAsync(Token, cancellationToken);
        var first = await store.ReadAsync(cancellationToken);
        Assert.Equal(TelegramBotStatus.AwaitingPairing, first.View.Status);
        Assert.True(first.View.CanStoreBotToken);
        Assert.True(first.View.SignedLinksEnabled);
        Assert.Equal("example_bot", first.View.BotUsername);
        Assert.DoesNotContain(Token, JsonSerializer.Serialize(first.View));
        Assert.Equal(new Uri($"https://api.telegram.org/bot{Token}/getMe"), botApi.Requests[0]);
        var stored = await db.TelegramBotSettings.AsNoTracking().SingleAsync(cancellationToken);
        Assert.Equal(123456789, stored.BotId);
        Assert.DoesNotContain(Token, Encoding.UTF8.GetString(stored.ProtectedBotToken!));
        Assert.Equal(Token, keyRing.Unprotect(stored.ProtectedBotToken!));

        var challenge = await store.StartPairingAsync(cancellationToken);
        Assert.True(await store.TryConsumePairingAsync(challenge.Code, 42, "@owner", cancellationToken));
        var paired = await store.ReadAsync(cancellationToken);
        Assert.NotNull(paired.View.OwnerPairedAt);
        await AssertConflictAsync(() => store.StartPairingAsync(cancellationToken));

        botApi.Failure = "webhook";
        await AssertConflictAsync(() => store.SaveTokenAsync(OtherBotToken, cancellationToken));
        var unchanged = await store.ReadAsync(cancellationToken);
        Assert.Equal((paired.Revision, Token, paired.View), (unchanged.Revision, unchanged.Token, unchanged.View));

        botApi.Failure = null;
        await store.SaveTokenAsync(RotatedToken, cancellationToken);
        var rotated = await store.ReadAsync(cancellationToken);
        Assert.Equal(paired.Revision + 1, rotated.Revision);
        Assert.Equal(RotatedToken, rotated.Token);
        Assert.Equal(42, rotated.OwnerUserId);
        Assert.Equal("@owner", rotated.View.OwnerDisplayName);
        Assert.Equal(paired.View.OwnerPairedAt, rotated.View.OwnerPairedAt);

        await store.SaveTokenAsync(OtherBotToken, cancellationToken);
        var switched = await store.ReadAsync(cancellationToken);
        Assert.Equal(OtherBotToken, switched.Token);
        Assert.Equal("other_bot", switched.View.BotUsername);
        Assert.Null(switched.OwnerUserId);
        Assert.Null(switched.View.OwnerDisplayName);
        Assert.Null(switched.View.OwnerPairedAt);
        Assert.Equal(TelegramBotStatus.AwaitingPairing, switched.View.Status);

        var pendingChallenge = await store.StartPairingAsync(cancellationToken);
        await store.SaveTokenAsync(Token, cancellationToken);
        Assert.Null((await store.ReadAsync(cancellationToken)).View.PairingExpiresAt);
        Assert.False(await store.TryConsumePairingAsync(pendingChallenge.Code, 42, "@owner", cancellationToken));

        var finalChallenge = await store.StartPairingAsync(cancellationToken);
        Assert.True(await store.TryConsumePairingAsync(finalChallenge.Code, 42, "@owner", cancellationToken));
        var beforeRemoval = await store.ReadAsync(cancellationToken);
        await store.RemoveTokenAsync(cancellationToken);
        var removed = await store.ReadAsync(cancellationToken);
        Assert.Equal(beforeRemoval.Revision + 1, removed.Revision);
        Assert.Equal(TelegramBotStatus.Off, removed.View.Status);
        Assert.False(removed.View.HasBotToken);
        Assert.Null(removed.Token);
        Assert.Null(removed.OwnerUserId);
        Assert.Null(removed.View.OwnerDisplayName);
        Assert.Null(removed.View.OwnerPairedAt);
        Assert.Null(removed.View.BotUsername);
        Assert.Null((await db.TelegramBotSettings.AsNoTracking().SingleAsync(cancellationToken)).BotId);
    }

    /// <summary>Only the newest unexpired challenge works, and concurrent attempts bind at most one owner.</summary>
    [Fact]
    public async Task PairingCodesExpireAndCanBeConsumedOnlyOnce()
    {
        await using var database = await OwnerBootstrapTestDatabase.CreateAsync();
        using var keys = new KeyDirectory();
        using var botApi = new FakeBotApi();
        var clock = new AuthClock();
        using var services = CreateServices(botApi, database, keys.Path, clock: clock);
        using var scope = services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<TelegramBotSettingsStore>();
        await using var db = database.CreateContext();
        var cancellationToken = TestCancellation;

        await store.SaveTokenAsync(Token, cancellationToken);
        var first = await store.StartPairingAsync(cancellationToken);
        Assert.Matches("^[A-Za-z0-9_-]{43}$", first.Code);
        Assert.Equal($"https://t.me/example_bot?start={first.Code}", first.DeepLink);
        Assert.Equal(clock.GetUtcNow().AddMinutes(5), first.ExpiresAt);
        var pendingRow = await db.TelegramBotSettings.AsNoTracking().SingleAsync(cancellationToken);
        Assert.Equal(SHA256.HashData(Encoding.ASCII.GetBytes(first.Code)), pendingRow.PairingCodeHash);
        var initial = await store.ReadAsync(cancellationToken);
        Assert.Equal(pendingRow.PairingExpiresAt, initial.View.PairingExpiresAt);
        Assert.DoesNotContain(first.Code, JsonSerializer.Serialize(initial.View));

        var replacement = await store.StartPairingAsync(cancellationToken);
        Assert.NotEqual(first.Code, replacement.Code);
        Assert.False(await store.TryConsumePairingAsync(first.Code, 42, "@owner", cancellationToken));
        Assert.False(await store.TryConsumePairingAsync(replacement.Code, 0, "@owner", cancellationToken));
        Assert.Equal(initial.Revision + 1, (await store.ReadAsync(cancellationToken)).Revision);

        await store.CancelPairingAsync(cancellationToken);
        Assert.False(await store.TryConsumePairingAsync(replacement.Code, 42, "@owner", cancellationToken));
        Assert.Null((await store.ReadAsync(cancellationToken)).View.PairingExpiresAt);

        var expired = await store.StartPairingAsync(cancellationToken);
        clock.Advance(TimeSpan.FromMinutes(5));
        Assert.Null((await store.ReadAsync(cancellationToken)).View.PairingExpiresAt);
        Assert.False(await store.TryConsumePairingAsync(expired.Code, 42, "@owner", cancellationToken));

        var active = await store.StartPairingAsync(cancellationToken);
        var revision = (await store.ReadAsync(cancellationToken)).Revision;
        using var replicaScope = services.CreateScope();
        var replica = replicaScope.ServiceProvider.GetRequiredService<TelegramBotSettingsStore>();
        var results = await Task.WhenAll(
            store.TryConsumePairingAsync(active.Code, 42, "@owner", cancellationToken),
            replica.TryConsumePairingAsync(active.Code, 43, "Other", cancellationToken));
        Assert.Single(results, succeeded => succeeded);
        Assert.False(await store.TryConsumePairingAsync(active.Code, 44, "Replay", cancellationToken));
        var paired = await store.ReadAsync(cancellationToken);
        Assert.Equal(revision + 1, paired.Revision);
        Assert.Equal(results[0] ? 42 : 43, paired.OwnerUserId);
        Assert.Equal(results[0] ? "@owner" : "Other", paired.View.OwnerDisplayName);
        Assert.Equal(TelegramBotStatus.Running, paired.View.Status);
        Assert.Null(paired.View.PairingExpiresAt);
        Assert.Null((await db.TelegramBotSettings.AsNoTracking().SingleAsync(cancellationToken)).PairingCodeHash);

        await store.UnpairOwnerAsync(cancellationToken);
        var unpaired = await store.ReadAsync(cancellationToken);
        Assert.Equal(Token, unpaired.Token);
        Assert.Null(unpaired.OwnerUserId);
        Assert.False(unpaired.View.IsPaired);
        Assert.Null(unpaired.View.OwnerPairedAt);
        Assert.Null(unpaired.View.OwnerDisplayName);

        var cancelledByRemoval = await store.StartPairingAsync(cancellationToken);
        await store.RemoveTokenAsync(cancellationToken);
        Assert.Null((await store.ReadAsync(cancellationToken)).View.PairingExpiresAt);
        Assert.False(await store.TryConsumePairingAsync(cancelledByRemoval.Code, 42, "@owner", cancellationToken));
    }

    /// <summary>Pairing requires a bot username and readable token, while an unreadable token can still be removed.</summary>
    [Fact]
    public async Task PairingRequiresAUsableBot()
    {
        await using var database = await OwnerBootstrapTestDatabase.CreateAsync();
        using var keys = new KeyDirectory();
        using var botApi = new FakeBotApi();
        using var services = CreateServices(botApi, database, keys.Path);
        using var scope = services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<TelegramBotSettingsStore>();
        var cancellationToken = TestCancellation;

        await store.SaveTokenAsync(Token, cancellationToken);
        await using var db = database.CreateContext();
        await db.TelegramBotSettings.ExecuteUpdateAsync(setters => setters.SetProperty(row => row.BotUsername, ""), cancellationToken);
        await AssertConflictAsync(() => store.StartPairingAsync(cancellationToken));

        await store.SaveTokenAsync(RotatedToken, cancellationToken);
        var pendingChallenge = await store.StartPairingAsync(cancellationToken);
        using var misconfiguredServices = CreateServices(botApi, database, keys.Path, apiBaseUrl: "https://bot-api.test/path");
        using var misconfiguredScope = misconfiguredServices.CreateScope();
        var misconfiguredSnapshot = await misconfiguredScope.ServiceProvider.GetRequiredService<TelegramBotSettingsStore>().ReadAsync(cancellationToken);
        Assert.Equal(TelegramBotManagement.Owner, misconfiguredSnapshot.View.Management);
        Assert.Equal(TelegramBotStatus.Blocked, misconfiguredSnapshot.View.Status);
        Assert.Null(misconfiguredSnapshot.Token);

        foreach (var keyFile in Directory.GetFiles(keys.Path, "key-*.xml"))
        {
            File.Delete(keyFile);
        }
        var blocked = await store.ReadAsync(cancellationToken);
        Assert.Equal(TelegramBotStatus.Blocked, blocked.View.Status);
        Assert.True(blocked.View.HasBotToken);
        Assert.Null(blocked.Token);
        Assert.False(await store.TryConsumePairingAsync(pendingChallenge.Code, 42, "@owner", cancellationToken));
        await AssertConflictAsync(() => store.StartPairingAsync(cancellationToken));
        await store.RemoveTokenAsync(cancellationToken);
        Assert.Equal(TelegramBotStatus.Off, (await store.ReadAsync(cancellationToken)).View.Status);
    }

    /// <summary>Asserts that the action fails with HTTP 409 Conflict.</summary>
    private static async Task AssertConflictAsync(Func<Task> action) =>
        Assert.Equal((int)HttpStatusCode.Conflict, (await Assert.ThrowsAsync<TelegramBotSettingsRejectedException>(action)).StatusCode);

    /// <summary>Builds a DI container with an unconfigured DbContext when the test must reject before database access.</summary>
    private static ServiceProvider CreateServices(FakeBotApi botApi, OwnerBootstrapTestDatabase? database = null, string? keyDirectory = null,
        string? token = null, string? ownerUserId = null, string? apiBaseUrl = null, bool hasSignedLinks = false, AuthClock? clock = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TelegramBot:Token"] = token,
            ["TelegramBot:OwnerUserId"] = ownerUserId,
            ["TelegramBot:OwnerSettings:KeyDirectory"] = keyDirectory,
            ["TelegramBot:ApiBaseUrl"] = apiBaseUrl,
            ["SignedLinks:SigningKey"] = hasSignedLinks ? Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)) : null,
        }).Build());
        services.AddSingleton<TimeProvider>(clock ?? new AuthClock());
        services.AddSingleton<SignedResourceLinks>();
        services.AddScoped(_ => database?.CreateContext() ?? new VioletDbContext(new DbContextOptions<VioletDbContext>()));
        services.AddTelegramBot();
        services.AddHttpClient(TelegramBotServices.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => botApi);
        return services.BuildServiceProvider(validateScopes: true);
    }

    /// <summary>Answers <c>getMe</c> and <c>getWebhookInfo</c> in memory and rejects any unexpected Bot API call.</summary>
    internal sealed class FakeBotApi : HttpMessageHandler
    {
        internal string? Failure { get; set; }
        internal List<Uri> Requests { get; } = [];

        /// <inheritdoc />
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            Requests.Add(uri);
            var isOtherBot = uri.AbsolutePath.StartsWith($"/bot{OtherBotToken}/", StringComparison.Ordinal);
            var response = (uri.Segments[^1], Failure) switch
            {
                ("getMe", "unauthorized") => new HttpResponseMessage(HttpStatusCode.Unauthorized)
                {
                    Content = JsonContent.Create(new { ok = false, error_code = 401, description = Token }),
                },
                ("getMe", "network") => throw new HttpRequestException(Token),
                ("getMe", "timeout") => throw new TaskCanceledException(Token),
                ("getMe", _) => Success(new
                {
                    id = isOtherBot ? 987654321 : 123456789,
                    is_bot = true,
                    first_name = "Test",
                    username = isOtherBot ? "other_bot" : "example_bot",
                }),
                ("getWebhookInfo", "notfound") => new HttpResponseMessage(HttpStatusCode.NotFound),
                ("getWebhookInfo", "malformed") => new HttpResponseMessage { Content = new StringContent(Token) },
                ("getWebhookInfo", _) => Success(new
                {
                    url = Failure == "webhook" ? $"https://webhook.test/{Token}" : "",
                    has_custom_certificate = false,
                    pending_update_count = 0,
                }),
                _ => throw new InvalidOperationException("Unexpected Bot API method."),
            };
            return Task.FromResult(response);
        }

        /// <summary>Wraps a result payload in Telegram's standard JSON envelope.</summary>
        private static HttpResponseMessage Success(object result) => new() { Content = JsonContent.Create(new { ok = true, result }) };
    }
}
