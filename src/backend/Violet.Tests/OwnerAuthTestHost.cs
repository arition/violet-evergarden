using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Net.Http.Headers;
using OtpNet;
using Xunit;

namespace Violet.Tests;

/// <summary>Hosts the browser auth routes with isolated storage, a controlled clock and explicit cookies.</summary>
internal static class OwnerAuthTestHost
{
    internal const string Origin = "https://violet.test";
    internal const string Password = "web-auth-fixture-password-γ";
    internal const string SetupToken = "1000000000000000000000000000000000000000000000000000000000000001";
    internal const string SessionCookie = "__Host-violet_session";
    internal const string TotpLoginCookie = "__Host-violet_totp_login";
    internal const string RegistrationCookie = "__Host-violet_passkey_registration";
    internal const string AssertionCookie = "__Host-violet_passkey_assertion";
    internal static CancellationToken TestCancellation => TestContext.Current.CancellationToken;

    /// <summary>Starts the real API with test-only deployment settings.</summary>
    internal static WebApplicationFactory<Program> Create(OwnerBootstrapTestDatabase? fixture = null, AuthClock? clock = null, string? keyRing = null,
        bool isSeeded = true, string? origin = Origin, string? proxy = null, int attemptsPerMinute = 60, bool hasAutomaticForwarding = false,
        string? blobRoot = null) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.UseEnvironment("Production")
            .ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Violet"] = fixture?.ConnectionString,
                ["OwnerBootstrap:Password"] = isSeeded && fixture is not null ? Password : null,
                ["OwnerBootstrap:SetupToken"] = isSeeded ? null : SetupToken,
                ["OwnerAuth:Origin"] = origin,
                ["OwnerAuth:TrustedProxy"] = proxy,
                ["OwnerAuth:AttemptsPerMinute"] = attemptsPerMinute.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["OwnerAuth:TotpKeyDirectory"] = keyRing,
                ["ForwardedHeaders_Enabled"] = hasAutomaticForwarding ? "true" : "false",
                ["Ingestion:BlobRoot"] = blobRoot,
                ["Retention:Enabled"] = "false",
            }))
            .ConfigureServices(services => services.AddSingleton<TimeProvider>(clock ?? new AuthClock())));

    /// <summary>Asserts an HTTP status without retaining the response body.</summary>
    internal static async Task AssertStatusAsync(HttpStatusCode status, Task<HttpResponseMessage> pendingResponse)
    {
        using var response = await pendingResponse;
        Assert.Equal(status, response.StatusCode);
    }

    /// <summary>Enrolls an authenticator through the API and retains its test-only secret.</summary>
    internal static async Task<Totp> EnrollTotpAsync(Browser browser, AuthClock clock)
    {
        using var start = await browser.PostAsync("/totp/start", new { password = Password });
        Assert.Equal(HttpStatusCode.OK, start.StatusCode);
        Assert.True(start.Headers.CacheControl?.NoStore);
        var json = await start.Content.ReadFromJsonAsync<JsonElement>(TestCancellation);
        var totp = new Totp(Base32Encoding.ToBytes(json.GetProperty("secret").GetString()!));
        await AssertStatusAsync(HttpStatusCode.NoContent,
            browser.PostAsync("/totp/confirm", new { code = totp.ComputeTotp(clock.GetUtcNow().UtcDateTime) }));
        return totp;
    }

    /// <summary>Creates and removes a private test-only Data Protection key ring directory.</summary>
    internal sealed class KeyDirectory : IDisposable
    {
        internal string Path { get; } = Directory.CreateTempSubdirectory("violet-auth-keys-").FullName;

        /// <inheritdoc />
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }

    /// <summary>Advances UTC and elapsed time together without waiting for a TOTP or ceremony window.</summary>
    internal sealed class AuthClock : TimeProvider
    {
        private readonly DateTimeOffset start = DateTimeOffset.UtcNow;
        private long elapsedTicks;

        /// <inheritdoc />
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        /// <inheritdoc />
        public override long GetTimestamp() => Interlocked.Read(ref elapsedTicks);

        /// <inheritdoc />
        public override DateTimeOffset GetUtcNow() => start.AddTicks(GetTimestamp());

        /// <summary>Moves forward by a controlled interval.</summary>
        internal void Advance(TimeSpan duration) => Interlocked.Add(ref elapsedTicks, duration.Ticks);
    }

    /// <summary>Stores and forwards cookie tokens explicitly so tests can try stale or cross-session proofs.</summary>
    internal sealed class Browser(HttpClient client) : IDisposable
    {
        private readonly Dictionary<string, string> cookies = [];

        /// <summary>Uses a logical HTTPS origin for the in-memory server.</summary>
        internal Browser(WebApplicationFactory<Program> app) : this(app.CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri(Origin),
            HandleCookies = false,
        }))
        { }

        /// <summary>Gets or replaces one cookie in this browser's jar.</summary>
        internal string? this[string name]
        {
            get => cookies.GetValueOrDefault(name);
            set
            {
                if (value is null)
                {
                    cookies.Remove(name);
                }
                else
                {
                    cookies[name] = value;
                }
            }
        }

        /// <summary>Sends a same-origin POST unless the test is checking transport or origin handling.</summary>
        internal Task<HttpResponseMessage> PostAsync(string route, object? body = null, string? origin = Origin,
            params (string Name, string Value)[] headers) => SendAsync(HttpMethod.Post, route, body, origin, headers);

        /// <summary>Sends a cookie-authenticated request for the current session.</summary>
        internal Task<HttpResponseMessage> GetSessionAsync() => SendAsync(HttpMethod.Get, "/session", null, null, []);

        /// <summary>Captures Set-Cookie across independent requests to the real route handlers.</summary>
        private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string route, object? body, string? origin,
            (string Name, string Value)[] headers)
        {
            using var request = new HttpRequestMessage(method, $"/api/auth{route}");
            if (body is not null)
            {
                request.Content = JsonContent.Create(body);
            }
            if (origin is not null)
            {
                request.Headers.Add("Origin", origin);
            }
            foreach (var (name, value) in headers)
            {
                request.Headers.Add(name, value);
            }
            if (cookies.Count != 0)
            {
                request.Headers.Add("Cookie", string.Join("; ", cookies.Select(cookie => $"{cookie.Key}={cookie.Value}")));
            }
            var response = await client.SendAsync(request, TestCancellation);
            if (response.Headers.TryGetValues("Set-Cookie", out var setCookies))
            {
                foreach (var header in setCookies)
                {
                    var cookie = SetCookieHeaderValue.Parse(header);
                    this[cookie.Name.Value!] = string.IsNullOrEmpty(cookie.Value.Value) ? null : cookie.Value.Value;
                }
            }
            return response;
        }

        /// <inheritdoc />
        public void Dispose() => client.Dispose();
    }
}
