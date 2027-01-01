using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Violet.Api;
using Xunit;
using static Violet.Tests.OwnerAuthTestHost;
using static Violet.Tests.OwnerCurationEndpointsTests;
using static Violet.Tests.TelegramBotSettingsStoreTests;
using static Violet.Tests.WorkspaceReadEndpointsTests;

namespace Violet.Tests;

/// <summary>Exercises the Telegram settings API with a real browser session, PostgreSQL, and an in-memory Bot API.</summary>
public sealed class TelegramBotEndpointsTests
{
    private const string SettingsPath = "/api/auth/telegram/settings";
    private const string TokenPath = "/api/auth/telegram/token";
    private const string PairingPath = "/api/auth/telegram/pairing";
    private const string OwnerPath = "/api/auth/telegram/owner";
    private static readonly (HttpMethod Method, string Path)[] MutationRoutes =
    [
        (HttpMethod.Put, TokenPath),
        (HttpMethod.Delete, TokenPath),
        (HttpMethod.Post, PairingPath),
        (HttpMethod.Delete, PairingPath),
        (HttpMethod.Delete, OwnerPath),
    ];

    /// <summary>Rejects unauthenticated, cross-origin, non-HTTPS, oversized, and unmapped requests without calling Telegram.</summary>
    [Fact]
    public async Task AllRoutesRequireAnOwnerSession()
    {
        await using var host = await TelegramSettingsHost.CreateAsync();
        await AssertStatusAsync(HttpStatusCode.Unauthorized, GetAsync(host.Client, SettingsPath, null, TestCancellation));
        foreach (var (method, path) in MutationRoutes)
        {
            await AssertStatusAsync(HttpStatusCode.Unauthorized, SendAsync(host.Client, method, path, null));
        }

        await AssertStatusAsync(HttpStatusCode.Forbidden, SendAsync(host.Client, HttpMethod.Delete, OwnerPath, host.Session, origin: null));
        await AssertStatusAsync(HttpStatusCode.Forbidden, SendAsync(host.Client, HttpMethod.Post, PairingPath, host.Session, origin: "https://other.test"));
        await AssertStatusAsync(HttpStatusCode.Forbidden, SendAsync(host.Client, HttpMethod.Get, "http://violet.test" + SettingsPath, host.Session));
        await AssertStatusAsync(HttpStatusCode.RequestEntityTooLarge, SendAsync(host.Client, HttpMethod.Put, TokenPath, host.Session,
            content: Json(new { token = new string('x', 8192) })));
        await AssertStatusAsync(HttpStatusCode.RequestEntityTooLarge, SendAsync(host.Client, HttpMethod.Post, PairingPath, host.Session,
            content: Json(new { token = Token })));
        await AssertStatusAsync(HttpStatusCode.BadRequest, SendAsync(host.Client, HttpMethod.Put, TokenPath, host.Session,
            content: Json(new { token = Token, apiBaseUrl = "https://other.test" })));
        Assert.Empty(host.BotApi.Requests);
    }

    /// <summary>Deployment credentials make every mutation read-only. Mixing them with owner key storage blocks the bot.</summary>
    [Theory]
    [InlineData(false, "Deployment", "Running")]
    [InlineData(true, "Unavailable", "Blocked")]
    public async Task DeploymentCredentialsLockAllMutations(bool hasKeyDirectory, string management, string status)
    {
        await using var host = await TelegramSettingsHost.CreateAsync(hasKeyDirectory: hasKeyDirectory, deploymentToken: Token);
        var view = await host.SendJsonAsync(HttpMethod.Get, SettingsPath);
        Assert.Equal(management, view.GetProperty("management").GetString());
        Assert.Equal(status, view.GetProperty("status").GetString());
        Assert.False(view.GetProperty("canStoreBotToken").GetBoolean());
        Assert.False(view.GetProperty("signedLinksEnabled").GetBoolean());
        foreach (var (method, path) in MutationRoutes)
        {
            await host.SendJsonAsync(method, path, method == HttpMethod.Put ? RotatedToken : null, HttpStatusCode.Conflict);
        }
        Assert.Empty(host.BotApi.Requests);
    }

    /// <summary>The owner can read settings without a key directory, but cannot store credentials or start pairing.</summary>
    [Fact]
    public async Task OwnerWithoutKeyStorageCannotSaveOrPair()
    {
        await using var host = await TelegramSettingsHost.CreateAsync(hasKeyDirectory: false);
        var view = await host.SendJsonAsync(HttpMethod.Get, SettingsPath);
        Assert.Equal("Owner", view.GetProperty("management").GetString());
        Assert.Equal("Off", view.GetProperty("status").GetString());
        Assert.False(view.GetProperty("canStoreBotToken").GetBoolean());
        await host.SendJsonAsync(HttpMethod.Put, TokenPath, Token, HttpStatusCode.Conflict);
        await host.SendJsonAsync(HttpMethod.Post, PairingPath, expectedStatus: HttpStatusCode.Conflict);
        Assert.Empty(host.BotApi.Requests);
    }

    /// <summary>Telegram errors and webhook URLs never reach the browser or replace a working bot.</summary>
    [Fact]
    public async Task FailedTokenChangesReturnSafeProblemsAndKeepTheSavedBot()
    {
        await using var host = await TelegramSettingsHost.CreateAsync();
        await host.SendJsonAsync(HttpMethod.Put, TokenPath, OtherBotToken);
        await host.SendJsonAsync(HttpMethod.Put, TokenPath, "malformed-secret", HttpStatusCode.BadRequest);
        host.BotApi.Failure = "unauthorized";
        await host.SendJsonAsync(HttpMethod.Put, TokenPath, Token, HttpStatusCode.BadRequest);
        host.BotApi.Failure = "network";
        await host.SendJsonAsync(HttpMethod.Put, TokenPath, Token, HttpStatusCode.ServiceUnavailable);
        host.BotApi.Failure = "webhook";
        var conflict = await host.SendJsonAsync(HttpMethod.Put, TokenPath, Token, HttpStatusCode.Conflict);
        Assert.Contains("active webhook", conflict.GetProperty("detail").GetString(), StringComparison.Ordinal);
        Assert.DoesNotContain(host.BotApi.Requests, uri => uri.AbsolutePath.EndsWith("/deleteWebhook", StringComparison.Ordinal));
        var view = await host.SendJsonAsync(HttpMethod.Get, SettingsPath);
        Assert.Equal("other_bot", view.GetProperty("botUsername").GetString());
    }

    /// <summary>Losing persisted keys prevents rotation and leaves the existing bot blocked until the owner removes it.</summary>
    [Fact]
    public async Task LostKeysReturnASafeServiceUnavailableProblem()
    {
        await using var host = await TelegramSettingsHost.CreateAsync();
        await host.SendJsonAsync(HttpMethod.Put, TokenPath, Token);
        foreach (var keyFile in Directory.GetFiles(host.KeyDirectory!, "key-*.xml"))
        {
            File.Delete(keyFile);
        }
        var problem = await host.SendJsonAsync(HttpMethod.Put, TokenPath, RotatedToken, HttpStatusCode.ServiceUnavailable);
        Assert.Contains("key storage", problem.GetProperty("detail").GetString(), StringComparison.Ordinal);
        var blocked = await host.SendJsonAsync(HttpMethod.Get, SettingsPath);
        Assert.Equal("Blocked", blocked.GetProperty("status").GetString());
        var removed = await host.SendJsonAsync(HttpMethod.Delete, TokenPath);
        Assert.Equal("Off", removed.GetProperty("status").GetString());
    }

    /// <summary>Returns the pairing code only when starting a challenge, and clears pending challenges on cancel or bot removal.</summary>
    [Fact]
    public async Task PairingChallengeIsReturnedOnceAndRevocable()
    {
        await using var host = await TelegramSettingsHost.CreateAsync(signingKey: TelegramCaptureTests.SigningKey);
        var saved = await host.SendJsonAsync(HttpMethod.Put, TokenPath, Token);
        Assert.Equal("Owner", saved.GetProperty("management").GetString());
        Assert.Equal("AwaitingPairing", saved.GetProperty("status").GetString());
        Assert.Equal("example_bot", saved.GetProperty("botUsername").GetString());
        Assert.True(saved.GetProperty("canStoreBotToken").GetBoolean());
        Assert.True(saved.GetProperty("hasBotToken").GetBoolean());
        Assert.True(saved.GetProperty("signedLinksEnabled").GetBoolean());

        var challenge = await host.SendJsonAsync(HttpMethod.Post, PairingPath);
        var code = challenge.GetProperty("code").GetString()!;
        Assert.Matches("^[A-Za-z0-9_-]{43}$", code);
        Assert.Equal($"https://t.me/example_bot?start={code}", challenge.GetProperty("deepLink").GetString());
        Assert.Equal(host.Clock.GetUtcNow().AddMinutes(5), challenge.GetProperty("expiresAt").GetDateTimeOffset());
        var settings = challenge.GetProperty("settings");
        Assert.DoesNotContain(code, settings.GetRawText(), StringComparison.Ordinal);
        host.AssertNotLogged(code);

        var pending = await host.SendJsonAsync(HttpMethod.Get, SettingsPath);
        Assert.True(pending.GetProperty("signedLinksEnabled").GetBoolean());
        Assert.DoesNotContain(code, pending.GetRawText(), StringComparison.Ordinal);
        Assert.Equal(settings.GetProperty("pairingExpiresAt").GetDateTimeOffset(), pending.GetProperty("pairingExpiresAt").GetDateTimeOffset());

        var cancelled = await host.SendJsonAsync(HttpMethod.Delete, PairingPath);
        Assert.Equal(JsonValueKind.Null, cancelled.GetProperty("pairingExpiresAt").ValueKind);
        Assert.True(cancelled.GetProperty("hasBotToken").GetBoolean());
        Assert.False(await host.TryConsumePairingAsync(code));

        await host.SendJsonAsync(HttpMethod.Post, PairingPath);
        var removed = await host.SendJsonAsync(HttpMethod.Delete, TokenPath);
        Assert.Equal("Off", removed.GetProperty("status").GetString());
        Assert.False(removed.GetProperty("hasBotToken").GetBoolean());
        Assert.Equal(JsonValueKind.Null, removed.GetProperty("botUsername").ValueKind);
        Assert.Equal(JsonValueKind.Null, removed.GetProperty("pairingExpiresAt").ValueKind);
    }

    /// <summary>Rotating the same bot's token preserves the paired account, while unpairing keeps the saved token ready to pair again.</summary>
    [Fact]
    public async Task RotationPreservesPairingUntilOwnerDisconnects()
    {
        await using var host = await TelegramSettingsHost.CreateAsync();
        await host.SendJsonAsync(HttpMethod.Put, TokenPath, Token);
        var challenge = await host.SendJsonAsync(HttpMethod.Post, PairingPath);
        Assert.True(await host.TryConsumePairingAsync(challenge.GetProperty("code").GetString()));

        var rotated = await host.SendJsonAsync(HttpMethod.Put, TokenPath, RotatedToken);
        Assert.Equal("Running", rotated.GetProperty("status").GetString());
        Assert.True(rotated.GetProperty("isPaired").GetBoolean());
        Assert.Equal("@owner", rotated.GetProperty("ownerDisplayName").GetString());
        Assert.Equal(JsonValueKind.String, rotated.GetProperty("ownerPairedAt").ValueKind);

        var unpaired = await host.SendJsonAsync(HttpMethod.Delete, OwnerPath);
        Assert.Equal("AwaitingPairing", unpaired.GetProperty("status").GetString());
        Assert.True(unpaired.GetProperty("hasBotToken").GetBoolean());
        Assert.False(unpaired.GetProperty("isPaired").GetBoolean());
        Assert.Equal(JsonValueKind.Null, unpaired.GetProperty("ownerDisplayName").ValueKind);
        Assert.Equal(JsonValueKind.Null, unpaired.GetProperty("ownerPairedAt").ValueKind);
    }

    /// <summary>Hosts the API against an isolated schema, key ring, and in-memory Bot API without background polling.</summary>
    private sealed class TelegramSettingsHost(OwnerBootstrapTestDatabase database, KeyDirectory? keys, FakeBotApi botApi,
        AuthClock clock, TelegramCaptureTests.TestLogs logs, WebApplicationFactory<Program> app, HttpClient client, string session) : IAsyncDisposable
    {
        internal FakeBotApi BotApi { get; } = botApi;
        internal AuthClock Clock { get; } = clock;
        internal HttpClient Client { get; } = client;
        internal string Session { get; } = session;
        internal string? KeyDirectory => keys?.Path;

        /// <summary>Boots the host and signs in with the seeded owner password.</summary>
        internal static async Task<TelegramSettingsHost> CreateAsync(bool hasKeyDirectory = true, string? deploymentToken = null,
            string? signingKey = null)
        {
            var database = await OwnerBootstrapTestDatabase.CreateAsync();
            var keys = hasKeyDirectory ? new KeyDirectory() : null;
            var botApi = new FakeBotApi();
            var clock = new AuthClock();
            var logs = new TelegramCaptureTests.TestLogs();
            WebApplicationFactory<Program>? app = null;
            HttpClient? client = null;
            try
            {
                app = Create(database, clock).WithWebHostBuilder(builder =>
                {
                    builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["TelegramBot:Token"] = deploymentToken,
                        ["TelegramBot:OwnerUserId"] = deploymentToken is null ? null : "42",
                        ["TelegramBot:OwnerSettings:KeyDirectory"] = keys?.Path,
                        ["TelegramBot:ApiBaseUrl"] = "https://bot-api.test",
                        ["SignedLinks:SigningKey"] = signingKey,
                    }));
                    builder.ConfigureLogging(logging => logging.AddProvider(logs));
                    builder.ConfigureServices(services =>
                    {
                        // Keep the background poller stopped so FakeBotApi sees only requests triggered by the endpoints under test.
                        services.Remove(services.Single(service => service.ImplementationType == typeof(TelegramPollingWorker)));
                        services.AddHttpClient(TelegramBotServices.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => botApi);
                    });
                });
                client = CreateReadClient(app);
                using var browser = new Browser(app);
                await AssertStatusAsync(HttpStatusCode.NoContent, browser.PostAsync("/login", new { password = Password }));
                return new TelegramSettingsHost(database, keys, botApi, clock, logs, app, client, browser[SessionCookie]!);
            }
            catch
            {
                client?.Dispose();
                if (app is not null)
                {
                    await app.DisposeAsync();
                }
                botApi.Dispose();
                keys?.Dispose();
                await database.DisposeAsync();
                throw;
            }
        }

        /// <summary>Sends an authenticated request and verifies cache headers, problem format, and secret redaction.</summary>
        internal async Task<JsonElement> SendJsonAsync(HttpMethod method, string path, string? token = null,
            HttpStatusCode expectedStatus = HttpStatusCode.OK)
        {
            using var response = await SendAsync(Client, method, path, Session, content: token is null ? null : Json(new { token }));
            Assert.Equal(expectedStatus, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
            var body = await response.Content.ReadFromJsonAsync<JsonElement>(TestCancellation);
            AssertNoSecrets(body.GetRawText(), token);
            foreach (var entry in logs.Entries)
            {
                AssertNoSecrets(entry, token);
            }
            if (expectedStatus != HttpStatusCode.OK)
            {
                Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
                Assert.Equal((int)expectedStatus, body.GetProperty("status").GetInt32());
            }
            return body;
        }

        /// <summary>Simulates the Telegram poller consuming a pairing code in a separate DI scope.</summary>
        internal async Task<bool> TryConsumePairingAsync(string? code, long userId = 42, string? displayName = "@owner")
        {
            await using var scope = app.Services.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<TelegramBotSettingsStore>()
                .TryConsumePairingAsync(code, userId, displayName, TestCancellation);
        }

        /// <summary>Asserts that a one-time value never appeared in application logs.</summary>
        internal void AssertNotLogged(string secret) =>
            Assert.All(logs.Entries, entry => Assert.DoesNotContain(secret, entry, StringComparison.Ordinal));

        /// <inheritdoc />
        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await app.DisposeAsync();
            BotApi.Dispose();
            keys?.Dispose();
            await database.DisposeAsync();
        }

        /// <summary>Checks that bot tokens, signing keys, and webhook URLs do not appear in text.</summary>
        private static void AssertNoSecrets(string text, string? submittedToken)
        {
            Assert.DoesNotContain(Token, text, StringComparison.Ordinal);
            Assert.DoesNotContain(RotatedToken, text, StringComparison.Ordinal);
            Assert.DoesNotContain(OtherBotToken, text, StringComparison.Ordinal);
            Assert.DoesNotContain(TelegramCaptureTests.SigningKey, text, StringComparison.Ordinal);
            Assert.DoesNotContain("webhook.test", text, StringComparison.Ordinal);
            if (submittedToken is not null)
            {
                Assert.DoesNotContain(submittedToken, text, StringComparison.Ordinal);
            }
        }
    }
}
