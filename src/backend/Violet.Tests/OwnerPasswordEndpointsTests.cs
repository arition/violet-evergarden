using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Net.Http.Headers;
using Xunit;
using static Violet.Tests.OwnerAuthTestHost;

namespace Violet.Tests;

/// <summary>Exercises cookie sessions, TOTP and credential throttling through the API.</summary>
public sealed class OwnerPasswordEndpointsTests
{
    /// <summary>Browser auth routes are disabled without a canonical origin and reject untrusted browser writes.</summary>
    [Fact]
    public async Task OwnerAuthRequiresConfiguredHttpsHostAndOrigin()
    {
        await using var disabled = Create(origin: null);
        using var disabledBrowser = new Browser(disabled);
        await AssertStatusAsync(HttpStatusCode.NotFound, disabledBrowser.PostAsync("/login", new { password = Password }));

        await using var enabled = Create();
        using var browser = new Browser(enabled);
        await AssertStatusAsync(HttpStatusCode.Forbidden, browser.PostAsync("/login", new { password = Password }, origin: null));
        await AssertStatusAsync(HttpStatusCode.Forbidden, browser.PostAsync("/login", new { password = Password }, "https://other.violet.test"));
        await AssertStatusAsync(HttpStatusCode.Forbidden, browser.PostAsync("/login", new { password = Password }, Origin, ("Host", "other.violet.test")));
        using var insecure = new Browser(enabled.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("http://violet.test") }));
        await AssertStatusAsync(HttpStatusCode.Forbidden,
            insecure.PostAsync("/login", new { password = Password }, Origin, ("X-Forwarded-Proto", "https"), ("X-Forwarded-For", "192.0.2.1")));
    }

    /// <summary>Rejects ambiguous transport configuration at startup.</summary>
    [Theory]
    [InlineData("http://violet.test", false)]
    [InlineData("https://violet.test/", false)]
    [InlineData("https://violet.test", true)]
    public async Task NonCanonicalOriginAndAutomaticForwardingFailStartup(string origin, bool hasAutomaticForwarding)
    {
        await using var app = Create(origin: origin, hasAutomaticForwarding: hasAutomaticForwarding);
        Assert.Throws<InvalidOperationException>(() => app.CreateClient());
    }

    /// <summary>Accepts a bootstrap cookie, rotates it at login, and clears expired and revoked cookies.</summary>
    [Fact]
    public async Task BootstrapAndPasswordSessionsExpireAndCanBeRevokedIndependently()
    {
        await using var fixture = await OwnerBootstrapTestDatabase.CreateAsync();
        var clock = new AuthClock();
        await using var app = Create(fixture, clock, isSeeded: false);
        using var browser = new Browser(app);
        using var other = new Browser(app);
        await AssertStatusAsync(HttpStatusCode.NoContent,
            browser.PostAsync("/setup", new { password = Password }, Origin, ("X-Violet-Setup-Token", SetupToken)));
        var bootstrapCookie = Assert.IsType<string>(browser[SessionCookie]);
        await AssertStatusAsync(HttpStatusCode.NoContent, browser.GetSessionAsync());
        await AssertStatusAsync(HttpStatusCode.Unauthorized, other.GetSessionAsync());

        using var login = await browser.PostAsync("/login", new { password = Password });
        Assert.Equal(HttpStatusCode.NoContent, login.StatusCode);
        Assert.True(login.Headers.CacheControl?.NoStore);
        var setCookie = SetCookieHeaderValue.Parse(Assert.Single(login.Headers.GetValues("Set-Cookie")));
        Assert.True(setCookie.HttpOnly);
        Assert.True(setCookie.Secure);
        Assert.Equal(SameSiteMode.Lax, setCookie.SameSite);
        Assert.False(setCookie.Domain.HasValue);
        Assert.Equal("/", setCookie.Path.Value);
        var loginCookie = Assert.IsType<string>(browser[SessionCookie]);
        Assert.NotEqual(bootstrapCookie, loginCookie);
        other[SessionCookie] = bootstrapCookie;
        await AssertStatusAsync(HttpStatusCode.Unauthorized, other.GetSessionAsync());
        Assert.Null(other[SessionCookie]);

        await AssertStatusAsync(HttpStatusCode.NoContent, other.PostAsync("/login", new { password = Password }));
        await AssertStatusAsync(HttpStatusCode.Forbidden, browser.PostAsync("/logout", origin: "https://other.violet.test"));
        await AssertStatusAsync(HttpStatusCode.NoContent, browser.GetSessionAsync());
        await AssertStatusAsync(HttpStatusCode.NoContent, browser.PostAsync("/logout"));
        Assert.Null(browser[SessionCookie]);
        browser[SessionCookie] = loginCookie;
        await AssertStatusAsync(HttpStatusCode.Unauthorized, browser.GetSessionAsync());
        Assert.Null(browser[SessionCookie]);
        await AssertStatusAsync(HttpStatusCode.NoContent, other.GetSessionAsync());
        clock.Advance(TimeSpan.FromHours(12) + TimeSpan.FromSeconds(1));
        await AssertStatusAsync(HttpStatusCode.Unauthorized, other.GetSessionAsync());
        Assert.Null(other[SessionCookie]);
    }

    /// <summary>Persists the encrypted secret across a restart and accepts each TOTP step at most once across hosts.</summary>
    [Fact]
    public async Task PasswordAndTotpRequireTheSameBrowserAndRejectCodeReplayAcrossHosts()
    {
        await using var fixture = await OwnerBootstrapTestDatabase.CreateAsync();
        using var keys = new KeyDirectory();
        var clock = new AuthClock();
        string code;
        string incorrectCode;
        await using (var setupApp = Create(fixture, clock, keys.Path))
        {
            using var setup = new Browser(setupApp);
            await AssertStatusAsync(HttpStatusCode.Unauthorized, setup.PostAsync("/totp/start", new { password = Password }));
            await AssertStatusAsync(HttpStatusCode.NoContent, setup.PostAsync("/login", new { password = Password }));
            await AssertStatusAsync(HttpStatusCode.Unauthorized, setup.PostAsync("/totp/start", new { password = "wrong-password-fixture" }));
            var authenticator = await EnrollTotpAsync(setup, clock);
            await AssertStatusAsync(HttpStatusCode.Conflict, setup.PostAsync("/totp/start", new { password = Password }));
            code = authenticator.ComputeTotp(clock.GetUtcNow().UtcDateTime);
            using var enrollmentReplay = new Browser(setupApp);
            await AssertStatusAsync(HttpStatusCode.Accepted, enrollmentReplay.PostAsync("/login", new { password = Password }));
            await AssertStatusAsync(HttpStatusCode.Unauthorized, enrollmentReplay.PostAsync("/login/totp", new { code }));
            clock.Advance(TimeSpan.FromSeconds(60));
            var now = clock.GetUtcNow().UtcDateTime;
            code = authenticator.ComputeTotp(now);
            var acceptedCodes = new[] { code, authenticator.ComputeTotp(now.AddSeconds(-30)), authenticator.ComputeTotp(now.AddSeconds(30)) };
            incorrectCode = new[] { "000000", "000001", "000002", "000003" }.First(candidate => !acceptedCodes.Contains(candidate));
        }

        await using var firstApp = Create(fixture, clock, keys.Path);
        await using var secondApp = Create(fixture, clock, keys.Path);
        using var first = new Browser(firstApp);
        using var second = new Browser(secondApp);
        using var unrelated = new Browser(firstApp);
        using var initial = await first.PostAsync("/login", new { password = Password });
        Assert.Equal(HttpStatusCode.Accepted, initial.StatusCode);
        Assert.True((await initial.Content.ReadFromJsonAsync<JsonElement>(TestCancellation)).GetProperty("totpRequired").GetBoolean());
        var continuation = Assert.IsType<string>(first[TotpLoginCookie]);
        Assert.Null(first[SessionCookie]);
        await AssertStatusAsync(HttpStatusCode.Unauthorized, first.GetSessionAsync());
        await AssertStatusAsync(HttpStatusCode.Unauthorized, unrelated.PostAsync("/login/totp", new { code }));
        await AssertStatusAsync(HttpStatusCode.Accepted, unrelated.PostAsync("/login", new { password = Password }));
        await AssertStatusAsync(HttpStatusCode.Unauthorized, unrelated.PostAsync("/login/totp", new { code = incorrectCode }));
        await AssertStatusAsync(HttpStatusCode.Unauthorized, unrelated.PostAsync("/login/totp", new { code }));
        await AssertStatusAsync(HttpStatusCode.Accepted, second.PostAsync("/login", new { password = Password }));

        var firstCompletion = first.PostAsync("/login/totp", new { code });
        var secondCompletion = second.PostAsync("/login/totp", new { code });
        using var firstResponse = await firstCompletion;
        using var secondResponse = await secondCompletion;
        Assert.Equal(new[] { HttpStatusCode.NoContent, HttpStatusCode.Unauthorized },
            new[] { firstResponse.StatusCode, secondResponse.StatusCode }.Order());
        await AssertStatusAsync(firstResponse.StatusCode, first.GetSessionAsync());
        await AssertStatusAsync(secondResponse.StatusCode, second.GetSessionAsync());
        first[TotpLoginCookie] = continuation;
        await AssertStatusAsync(HttpStatusCode.Unauthorized, first.PostAsync("/login/totp", new { code }));
        Assert.Null(first[TotpLoginCookie]);

        await using var missingKeysApp = Create(fixture, clock);
        using var missingKeys = new Browser(missingKeysApp);
        await AssertStatusAsync(HttpStatusCode.Accepted, missingKeys.PostAsync("/login", new { password = Password }));
        await AssertStatusAsync(HttpStatusCode.ServiceUnavailable, missingKeys.PostAsync("/login/totp", new { code }));
        Assert.Null(missingKeys[SessionCookie]);
    }

    /// <summary>Throttles repeated bad passwords for one forwarded address without spending another address's quota.</summary>
    [Fact]
    public async Task BruteForceRateLimitUsesOnlyTheExplicitlyTrustedProxy()
    {
        await using var fixture = await OwnerBootstrapTestDatabase.CreateAsync();
        var clock = new AuthClock();
        await using var app = Create(fixture, clock, proxy: "127.0.0.1", attemptsPerMinute: 3);
        app.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
        using var browser = new Browser(app.CreateClient());
        for (var attempt = 0; attempt < 3; attempt++)
        {
            await AssertStatusAsync(HttpStatusCode.Unauthorized, ProxiedLoginAsync(browser, "192.0.2.10", "wrong-fixture-password"));
        }
        using var throttled = await ProxiedLoginAsync(browser, "192.0.2.10", Password);
        Assert.Equal(HttpStatusCode.TooManyRequests, throttled.StatusCode);
        Assert.True(throttled.Headers.RetryAfter?.Delta > TimeSpan.Zero);
        Assert.Null(browser[SessionCookie]);
        await AssertStatusAsync(HttpStatusCode.NoContent, ProxiedLoginAsync(browser, "192.0.2.11", Password));
        clock.Advance(TimeSpan.FromSeconds(61));
        await AssertStatusAsync(HttpStatusCode.NoContent, ProxiedLoginAsync(browser, "192.0.2.10", Password));

        await using var untrusted = Create(fixture, proxy: "192.0.2.20");
        untrusted.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
        using var direct = new Browser(untrusted.CreateClient());
        await AssertStatusAsync(HttpStatusCode.Forbidden, ProxiedLoginAsync(direct, "192.0.2.11", Password));
        Assert.Null(direct[SessionCookie]);
    }

    /// <summary>Models the headers that the configured TLS proxy replaces before sending a request to Kestrel.</summary>
    private static Task<HttpResponseMessage> ProxiedLoginAsync(Browser browser, string ip, string password) =>
        browser.PostAsync("/login", new { password }, Origin, ("Host", "violet.test"), ("X-Forwarded-Proto", "https"), ("X-Forwarded-For", ip));
}
