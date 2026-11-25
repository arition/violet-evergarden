using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Xunit;
using static Violet.Tests.OwnerAuthTestHost;

namespace Violet.Tests;

/// <summary>Exercises pairing, issuance, scope and revocation against the real API and PostgreSQL.</summary>
public sealed class DeviceAuthEndpointsTests
{
    private const string Devices = "/api/auth/devices";
    private const string ExtensionOrigin = "moz-extension://violet-fixture";
    private const string Preflight = "/api/ingest/preflight";

    /// <summary>Approval alone cannot claim the pairing, and concurrent exchanges deliver only one bearer.</summary>
    [Fact]
    public async Task PairingRequiresOwnerApprovalAndAllowsOnlyOneExchangeWithRequesterProof()
    {
        await using var database = await OwnerBootstrapTestDatabase.CreateAsync();
        using var blobs = new TestBlobDirectory();
        await using var app = Create(database, blobRoot: blobs.Path);
        using var extension = CreateClient(app);
        using var owner = new Browser(app);
        using var anonymous = new Browser(app);
        await AssertStatusAsync(HttpStatusCode.NoContent, owner.PostAsync("/login", new { password = Password }));

        var challenge = await ReadOkAsync(SendAsync(extension, HttpMethod.Post, $"{Devices}/pair-request", new { name = "  Work browser  " },
            origin: ExtensionOrigin));
        var approvalCode = challenge.GetProperty("approvalCode").GetString()!;
        var requesterProof = challenge.GetProperty("requesterProof").GetString()!;
        Assert.True(approvalCode != requesterProof);
        Assert.False(challenge.TryGetProperty("token", out _));
        await AssertStatusAsync(HttpStatusCode.Accepted, ExchangeAsync(extension, requesterProof));

        var approval = new { approvalCode };
        await AssertStatusAsync(HttpStatusCode.Unauthorized, anonymous.PostAsync("/devices/pair-approve", approval));
        await AssertStatusAsync(HttpStatusCode.Forbidden, owner.PostAsync("/devices/pair-approve", approval, origin: ExtensionOrigin));
        await AssertStatusAsync(HttpStatusCode.Forbidden, owner.PostAsync("/devices/pair-approve", approval, origin: null));
        await AssertStatusAsync(HttpStatusCode.NotFound, owner.PostAsync("/devices/pair-approve", new { approvalCode = requesterProof }));
        await AssertStatusAsync(HttpStatusCode.NoContent, owner.PostAsync("/devices/pair-approve", approval));
        await AssertStatusAsync(HttpStatusCode.NotFound, owner.PostAsync("/devices/pair-approve", approval));
        await AssertStatusAsync(HttpStatusCode.Unauthorized, ExchangeAsync(extension, approvalCode));

        var exchanges = await Task.WhenAll(ExchangeAsync(extension, requesterProof), ExchangeAsync(extension, requesterProof));
        using var granted = Assert.Single(exchanges, response => response.StatusCode == HttpStatusCode.OK);
        using var rejected = Assert.Single(exchanges, response => response.StatusCode == HttpStatusCode.Unauthorized);
        var grant = await ReadOkAsync(Task.FromResult(granted));
        var token = ReadBearer(grant);
        var id = grant.GetProperty("device").GetProperty("id").GetGuid();
        await AssertStatusAsync(HttpStatusCode.Unauthorized, ExchangeAsync(extension, requesterProof));
        await ReadOkAsync(SendAsync(extension, HttpMethod.Post, Preflight, new { }, bearer: token, origin: ExtensionOrigin));

        var devices = await ReadOkAsync(SendAsync(extension, HttpMethod.Get, Devices, session: owner[SessionCookie]));
        var device = Assert.Single(devices.EnumerateArray());
        Assert.Equal(id, device.GetProperty("id").GetGuid());
        Assert.Equal("Work browser", device.GetProperty("name").GetString());
        Assert.Equal("capture", Assert.Single(device.GetProperty("scopes").EnumerateArray()).GetString());
        Assert.False(device.TryGetProperty("token", out _));
        Assert.False(device.TryGetProperty("tokenHash", out _));
        await AssertStatusAsync(HttpStatusCode.BadRequest, owner.PostAsync("/devices/token", new { name = "   " }));
        await AssertStatusAsync(HttpStatusCode.BadRequest, owner.PostAsync("/devices/token", new { name = "Bad\nName" }));
        await AssertStatusAsync(HttpStatusCode.BadRequest, SendAsync(extension, HttpMethod.Post, $"{Devices}/pair-request", new { name = new string('a', 129) }));
        await AssertStatusAsync(HttpStatusCode.NotFound, owner.PostAsync($"/devices/{Guid.NewGuid()}/revoke"));
        await using var db = database.CreateContext();
        var stored = await db.DeviceTokens.SingleAsync(TestCancellation);
        Assert.Equal(SHA256.HashData(Encoding.ASCII.GetBytes(token)), stored.TokenHash);
    }

    /// <summary>Revoking one device blocks its next capture even in a different API host without disturbing other credentials.</summary>
    [Fact]
    public async Task ManualTokensCaptureAcrossHostsAndRevocationImmediatelyBlocksOnlyOneDevice()
    {
        await using var database = await OwnerBootstrapTestDatabase.CreateAsync();
        using var blobs = new TestBlobDirectory();
        await using var issuingHost = Create(database, blobRoot: blobs.Path);
        await using var captureHost = Create(database, blobRoot: blobs.Path);
        using var admin = CreateClient(issuingHost);
        using var extension = CreateClient(captureHost);
        using var owner = new Browser(issuingHost);
        await AssertStatusAsync(HttpStatusCode.NoContent, owner.PostAsync("/login", new { password = Password }));
        var session = owner[SessionCookie];
        var first = await ReadOkAsync(owner.PostAsync("/devices/token", new { name = "Firefox" }));
        var firstToken = ReadBearer(first);
        var firstId = first.GetProperty("device").GetProperty("id").GetGuid();
        var second = await ReadOkAsync(owner.PostAsync("/devices/token", new { name = "Chromium" }));
        var secondToken = ReadBearer(second);
        Assert.True(firstToken != secondToken);

        await AssertStatusAsync(HttpStatusCode.Unauthorized, SendAsync(extension, HttpMethod.Post, Preflight, new { }, session: session, origin: Origin));
        await AssertStatusAsync(HttpStatusCode.Unauthorized, SendAsync(extension, HttpMethod.Post, Preflight, new { }, bearer: session));
        using (var duplicateAuth = new HttpRequestMessage(HttpMethod.Post, Preflight) { Content = JsonContent.Create(new { }) })
        {
            duplicateAuth.Headers.TryAddWithoutValidation("Authorization", [$"Bearer {firstToken}", $"Bearer {secondToken}"]);
            using var duplicateResponse = await extension.SendAsync(duplicateAuth, TestCancellation);
            Assert.Equal(HttpStatusCode.Unauthorized, duplicateResponse.StatusCode);
        }
        await AssertStatusAsync(HttpStatusCode.OK, SendAsync(extension, HttpMethod.Post, Preflight, new { }, bearer: firstToken, origin: ExtensionOrigin));
        await AssertStatusAsync(HttpStatusCode.OK, SendAsync(extension, HttpMethod.Post, Preflight, new { }, bearer: secondToken));

        using var pixels = new Image<Rgba32>(12, 12, new Rgba32(148, 0, 211));
        using var png = new MemoryStream();
        await pixels.SaveAsPngAsync(png, TestCancellation);
        var webpage = new { tier = "Stream", url = "https://example.test/paired-capture", readableMarkdown = "Paired content" };
        var image = new { tier = "Vault", url = "https://example.test/capture.png", bytes = png.ToArray() };
        await AssertStatusAsync(HttpStatusCode.OK, SendAsync(extension, HttpMethod.Post, "/api/ingest/webpage", webpage, bearer: firstToken));
        await AssertStatusAsync(HttpStatusCode.OK, SendAsync(extension, HttpMethod.Post, "/api/ingest/image", image, bearer: secondToken));
        await AssertStatusAsync(HttpStatusCode.NotFound, SendAsync(extension, HttpMethod.Post, "/api/ingest/url", webpage, bearer: firstToken));
        await AssertStatusAsync(HttpStatusCode.NotFound, SendAsync(extension, HttpMethod.Get, "/api/collections", bearer: firstToken));
        await AssertStatusAsync(HttpStatusCode.Forbidden, SendAsync(extension, HttpMethod.Post, Preflight, new { }, bearer: firstToken,
            uri: new Uri("http://violet.test" + Preflight)));
        await AssertStatusAsync(HttpStatusCode.Forbidden, SendAsync(extension, HttpMethod.Post, Preflight, new { }, bearer: firstToken,
            uri: new Uri("https://violet.test:444" + Preflight)));

        await AssertStatusAsync(HttpStatusCode.Unauthorized, SendAsync(admin, HttpMethod.Get, Devices, bearer: secondToken));
        await AssertStatusAsync(HttpStatusCode.Unauthorized, SendAsync(admin, HttpMethod.Get, "/api/auth/session", bearer: secondToken));
        await AssertStatusAsync(HttpStatusCode.Unauthorized, SendAsync(admin, HttpMethod.Post, $"{Devices}/token", new { name = "Not owner" },
            bearer: secondToken, origin: Origin));
        var revokeRoute = $"{Devices}/{firstId}/revoke";
        await AssertStatusAsync(HttpStatusCode.Unauthorized, SendAsync(admin, HttpMethod.Post, revokeRoute, bearer: secondToken, origin: Origin));
        await AssertStatusAsync(HttpStatusCode.Forbidden, SendAsync(admin, HttpMethod.Post, revokeRoute, session: session, origin: ExtensionOrigin));
        await AssertStatusAsync(HttpStatusCode.NoContent, SendAsync(admin, HttpMethod.Post, revokeRoute, session: session, origin: Origin));
        await AssertStatusAsync(HttpStatusCode.NotFound, SendAsync(admin, HttpMethod.Post, revokeRoute, session: session, origin: Origin));

        using var blocked = await SendAsync(extension, HttpMethod.Post, Preflight, new { }, bearer: firstToken, session: session);
        Assert.Equal(HttpStatusCode.Unauthorized, blocked.StatusCode);
        Assert.Equal("Bearer", Assert.Single(blocked.Headers.WwwAuthenticate).Scheme);
        await AssertStatusAsync(HttpStatusCode.OK, SendAsync(extension, HttpMethod.Post, Preflight, new { }, bearer: secondToken));
        await AssertStatusAsync(HttpStatusCode.NoContent, owner.GetSessionAsync());

        await using var local = LocalDevelopmentEndpointsTests.CreateFactory("Development", isEnabled: true, blobRoot: blobs.Path,
            connectionString: database.ConnectionString).WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, cfg) =>
            cfg.AddInMemoryCollection(new Dictionary<string, string?> { ["OwnerAuth:Origin"] = Origin })));
        local.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
        using var loopback = local.CreateClient();
        await AssertStatusAsync(HttpStatusCode.OK, SendAsync(loopback, HttpMethod.Post, Preflight, new { }));
        await AssertStatusAsync(HttpStatusCode.Forbidden, SendAsync(loopback, HttpMethod.Post, Preflight, new { }, bearer: firstToken));

        var listed = await ReadOkAsync(SendAsync(admin, HttpMethod.Get, Devices, session: session));
        Assert.NotEqual(JsonValueKind.Null, Assert.Single(listed.EnumerateArray(), entry => entry.GetProperty("id").GetGuid() == firstId)
            .GetProperty("revokedAt").ValueKind);

        await using var db = database.CreateContext();
        var secondId = second.GetProperty("device").GetProperty("id").GetGuid();
        await db.DeviceTokens.Where(device => device.Id == secondId)
            .ExecuteUpdateAsync(setter => setter.SetProperty(device => device.Scopes, Array.Empty<string>()), TestCancellation);
        await AssertStatusAsync(HttpStatusCode.Unauthorized, SendAsync(extension, HttpMethod.Post, Preflight, new { }, bearer: secondToken));
    }

    /// <summary>Approved proofs still expire, and pairing request limits are separate from owner sign-in.</summary>
    [Fact]
    public async Task PairingExpiresAndThrottlesWithoutBlockingOwnerSignIn()
    {
        await using var database = await OwnerBootstrapTestDatabase.CreateAsync();
        var clock = new AuthClock();
        await using var app = Create(database, clock);
        using var client = CreateClient(app);
        using var owner = new Browser(app);
        await AssertStatusAsync(HttpStatusCode.NoContent, owner.PostAsync("/login", new { password = Password }));
        var challenge = await ReadOkAsync(SendAsync(client, HttpMethod.Post, $"{Devices}/pair-request", new { name = "Expiring" }));
        var approvalCode = challenge.GetProperty("approvalCode").GetString();
        var proof = challenge.GetProperty("requesterProof").GetString()!;
        await AssertStatusAsync(HttpStatusCode.NoContent, owner.PostAsync("/devices/pair-approve", new { approvalCode }));
        var waiting = await ReadOkAsync(SendAsync(client, HttpMethod.Post, $"{Devices}/pair-request", new { name = "Never approved" }));
        clock.Advance(challenge.GetProperty("expiresAt").GetDateTimeOffset() - clock.GetUtcNow());
        await AssertStatusAsync(HttpStatusCode.Unauthorized, ExchangeAsync(client, proof));
        await AssertStatusAsync(HttpStatusCode.NotFound, owner.PostAsync("/devices/pair-approve",
            new { approvalCode = waiting.GetProperty("approvalCode").GetString() }));

        for (var attempt = 1; attempt < 30; attempt++)
        {
            await AssertStatusAsync(HttpStatusCode.Unauthorized, ExchangeAsync(client, proof));
        }
        using var throttled = await ExchangeAsync(client, proof);
        Assert.Equal(HttpStatusCode.TooManyRequests, throttled.StatusCode);
        Assert.NotNull(throttled.Headers.RetryAfter);
        using var freshOwner = new Browser(app);
        await AssertStatusAsync(HttpStatusCode.NoContent, freshOwner.PostAsync("/login", new { password = Password }));
        clock.Advance(TimeSpan.FromMinutes(1));
        await AssertStatusAsync(HttpStatusCode.OK, SendAsync(client, HttpMethod.Post, $"{Devices}/pair-request", new { name = "Retry" }));
    }

    /// <summary>The process refuses new pairings at capacity and reclaims expired entries.</summary>
    [Fact]
    public async Task OutstandingPairingsAreBoundedAndExpiredSlotsCanBeReused()
    {
        await using var database = await OwnerBootstrapTestDatabase.CreateAsync();
        var clock = new AuthClock();
        await using var app = Create(database, clock);
        using var client = CreateClient(app);
        for (var index = 0; index < 128; index++)
        {
            if (index != 0 && index % 30 == 0)
            {
                clock.Advance(TimeSpan.FromMinutes(1));
            }
            await AssertStatusAsync(HttpStatusCode.OK, SendAsync(client, HttpMethod.Post, $"{Devices}/pair-request", new { name = "Pending" }));
        }
        await AssertStatusAsync(HttpStatusCode.TooManyRequests, SendAsync(client, HttpMethod.Post, $"{Devices}/pair-request", new { name = "At capacity" }));
        clock.Advance(TimeSpan.FromMinutes(1));
        await AssertStatusAsync(HttpStatusCode.OK, SendAsync(client, HttpMethod.Post, $"{Devices}/pair-request", new { name = "Reclaimed" }));
    }

    /// <summary>Only the configured proxy can convey HTTPS; it cannot substitute the public Host header.</summary>
    [Fact]
    public async Task OnlyTrustedProxyCanAssertHttpsForPairingAndCapture()
    {
        await using var database = await OwnerBootstrapTestDatabase.CreateAsync();
        using var blobs = new TestBlobDirectory();
        await using var trusted = Create(database, proxy: "127.0.0.1", blobRoot: blobs.Path);
        trusted.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
        await using var untrusted = Create(database, proxy: "192.0.2.12", blobRoot: blobs.Path);
        untrusted.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
        using var owner = new Browser(trusted.CreateClient());
        (string Name, string Value)[] proxyHeaders = [("Host", "violet.test"), ("X-Forwarded-For", "198.51.100.25"), ("X-Forwarded-Proto", "https")];
        await AssertStatusAsync(HttpStatusCode.NoContent, owner.PostAsync("/login", new { password = Password }, Origin, proxyHeaders));
        var token = ReadBearer(await ReadOkAsync(owner.PostAsync("/devices/token", new { name = "Proxied" }, Origin, proxyHeaders)));
        using var fromTrustedPeer = trusted.CreateClient();
        using var fromUntrustedPeer = untrusted.CreateClient();

        await SendViaProxyAsync(fromUntrustedPeer, Preflight, "violet.test", HttpStatusCode.Forbidden);
        await SendViaProxyAsync(fromTrustedPeer, Preflight, "wrong.test", HttpStatusCode.Forbidden);
        await SendViaProxyAsync(fromTrustedPeer, Preflight, "violet.test", HttpStatusCode.Forbidden, sendForwardedFor: false);
        await SendViaProxyAsync(fromTrustedPeer, Preflight, "violet.test", HttpStatusCode.OK);
        await SendViaProxyAsync(fromUntrustedPeer, $"{Devices}/pair-request", "violet.test", HttpStatusCode.Forbidden);
        await SendViaProxyAsync(fromTrustedPeer, $"{Devices}/pair-request", "violet.test", HttpStatusCode.OK);

        async Task SendViaProxyAsync(HttpClient client, string path, string host, HttpStatusCode expected, bool sendForwardedFor = true)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = JsonContent.Create(new { name = "Via proxy" }) };
            request.Headers.Host = host;
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.Add("Origin", ExtensionOrigin);
            if (sendForwardedFor)
            {
                request.Headers.Add("X-Forwarded-For", "198.51.100.25");
            }
            request.Headers.Add("X-Forwarded-Proto", "https");
            request.Headers.Add("X-Forwarded-Host", "violet.test");
            using var response = await client.SendAsync(request, TestCancellation);
            Assert.Equal(expected, response.StatusCode);
        }
    }

    /// <summary>Creates an HTTPS test client that never attaches cookies implicitly.</summary>
    private static HttpClient CreateClient(WebApplicationFactory<Program> app) => app.CreateClient(new WebApplicationFactoryClientOptions
    {
        BaseAddress = new Uri(Origin),
        HandleCookies = false,
    });

    /// <summary>Claims an approved pairing using only the requester proof.</summary>
    private static Task<HttpResponseMessage> ExchangeAsync(HttpClient client, string requesterProof) =>
        SendAsync(client, HttpMethod.Post, $"{Devices}/pair-exchange", new { requesterProof }, origin: ExtensionOrigin);

    /// <summary>Sends one request with only the credentials selected by the test.</summary>
    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, string path, object? body = null,
        string? bearer = null, string? session = null, string? origin = null, Uri? uri = null)
    {
        using var request = new HttpRequestMessage(method, uri ?? new Uri(path, UriKind.Relative));
        if (body is not null)
        {
            request.Content = JsonContent.Create(body);
        }
        if (bearer is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        }
        if (session is not null)
        {
            request.Headers.Add("Cookie", $"{SessionCookie}={session}");
        }
        if (origin is not null)
        {
            request.Headers.Add("Origin", origin);
        }
        return await client.SendAsync(request, TestCancellation);
    }

    /// <summary>Reads a credential or device list response and checks that it is neither cached nor CORS-enabled.</summary>
    private static async Task<JsonElement> ReadOkAsync(Task<HttpResponseMessage> pending)
    {
        using var response = await pending;
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.False(response.Headers.Contains("Access-Control-Allow-Origin"));
        return await response.Content.ReadFromJsonAsync<JsonElement>(TestCancellation);
    }

    /// <summary>Reads the issued bearer and checks its credential family.</summary>
    private static string ReadBearer(JsonElement grant)
    {
        var token = grant.GetProperty("token").GetString()!;
        Assert.StartsWith("ve_pat_", token, StringComparison.Ordinal);
        return token;
    }
}
