using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Configuration;
using Violet.Infrastructure.BlobStorage;
using Violet.Infrastructure.Persistence.Entities;
using Xunit;
using static Violet.Tests.OwnerAuthTestHost;

namespace Violet.Tests;

/// <summary>Exercises owner issuance and signed reads against stored snapshot and media bytes.</summary>
public sealed class SignedResourceEndpointsTests
{
    private const string Html = "<!doctype html><html><body><p>Archived snapshot ✿</p></body></html>";
    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+a8uoAAAAASUVORK5CYII=");

    /// <summary>Reads both resource kinds with no cookies or bearer and checks their isolation headers and exact bytes.</summary>
    [Fact]
    public async Task OwnerLinksReadArchivedHtmlAndOriginalMediaWithoutCredentials()
    {
        await using var host = await ResourceHost.CreateAsync();
        var id = Guid.NewGuid();
        await host.AddSnapshotAsync(id);
        await host.AddAssetAsync(id, Png, "image/png");
        await using var app = host.CreateApp(host.Key);
        using var owner = await SignInAsync(app);
        using var guest = CreateClient(app);
        var snapshot = await IssueAsync(owner, "snapshot", id);
        var media = await IssueAsync(owner, "media", id);
        var expires = host.Clock.GetUtcNow().ToUnixTimeSeconds() + 300;
        Assert.Equal(host.Sign("snapshot", $"/api/snapshots/{id:D}/raw", id, expires), snapshot);
        Assert.Equal(host.Sign("media", $"/api/media/{id:D}/raw", id, expires), media);

        using var frameRequest = new HttpRequestMessage(HttpMethod.Get, snapshot);
        frameRequest.Headers.Add("Origin", "null");
        using var frame = await guest.SendAsync(frameRequest, TestCancellation);
        Assert.Equal(HttpStatusCode.OK, frame.StatusCode);
        Assert.Equal("text/html; charset=utf-8", frame.Content.Headers.ContentType?.ToString());
        Assert.Equal(Html, await frame.Content.ReadAsStringAsync(TestCancellation));
        AssertHeaders(frame, "sandbox; default-src 'none'; img-src data: blob:; style-src 'unsafe-inline'; font-src data:");

        using var image = await guest.GetAsync(media, TestCancellation);
        Assert.Equal(HttpStatusCode.OK, image.StatusCode);
        Assert.Equal("image/png", image.Content.Headers.ContentType?.ToString());
        Assert.Equal(Png, await image.Content.ReadAsByteArrayAsync(TestCancellation));
        AssertHeaders(image, "sandbox; default-src 'none'");
    }

    /// <summary>Only the original kind, ID, expiry and signature authorize a read, and only within the lifetime limit.</summary>
    [Fact]
    public async Task RejectsTamperedExpiredAndCrossResourceLinks()
    {
        await using var host = await ResourceHost.CreateAsync();
        var id = Guid.NewGuid();
        var otherId = Guid.NewGuid();
        await host.AddSnapshotAsync(id);
        await host.AddSnapshotAsync(otherId);
        await host.AddAssetAsync(id, Png, "image/png");
        await using var app = host.CreateApp(host.Key);
        using var owner = await SignInAsync(app);
        using var guest = CreateClient(app);
        var snapshot = await IssueAsync(owner, "snapshot", id);
        var media = await IssueAsync(owner, "media", id);
        var snapshotPath = $"/api/snapshots/{id:D}/raw";
        var query = QueryHelpers.ParseQuery(new Uri(new Uri(Origin), snapshot).Query);
        var expiry = long.Parse(query["exp"].ToString(), CultureInfo.InvariantCulture);
        var signature = query["sig"].ToString();
        var changed = (signature[0] == '0' ? '1' : '0') + signature[1..];
        var invalidLinks = new[]
        {
            $"{snapshotPath}?exp={expiry}&sig={changed}",
            $"{snapshotPath}?exp={expiry - 1}&sig={signature}",
            $"{snapshotPath}?exp=0{expiry}&sig={signature}",
            $"{snapshot}?sig={signature}",
            $"{snapshot}?exp={expiry}",
            $"{snapshotPath}?exp={expiry}",
            snapshot.Replace(id.ToString("D"), otherId.ToString("D"), StringComparison.Ordinal),
            snapshot.Replace("/snapshots/", "/media/", StringComparison.Ordinal),
            media.Replace("/media/", "/snapshots/", StringComparison.Ordinal),
            host.Sign("snapshot", snapshotPath, id, expiry + 1),
        };
        foreach (var link in invalidLinks)
        {
            await AssertStatusAsync(HttpStatusCode.Unauthorized, guest.GetAsync(link, TestCancellation));
        }
        await AssertStatusAsync(HttpStatusCode.Unauthorized, owner.GetAsync(snapshotPath, TestCancellation));

        host.Clock.Advance(TimeSpan.FromMinutes(5));
        await AssertStatusAsync(HttpStatusCode.Unauthorized, guest.GetAsync(snapshot, TestCancellation));
        await AssertStatusAsync(HttpStatusCode.Unauthorized, guest.GetAsync(media, TestCancellation));
    }

    /// <summary>Owner issuance checks the session and origin; reads still require the configured HTTPS host.</summary>
    [Fact]
    public async Task MintingRequiresOwnerSessionAndSameOriginHttps()
    {
        await using var host = await ResourceHost.CreateAsync();
        var id = Guid.NewGuid();
        await host.AddSnapshotAsync(id);
        await using var app = host.CreateApp(host.Key);
        using var owner = await SignInAsync(app);
        using var guest = CreateClient(app);
        var mint = $"/api/auth/signed-links/snapshot/{id:D}";
        await AssertStatusAsync(HttpStatusCode.Unauthorized, PostAsync(guest, mint));
        await AssertStatusAsync(HttpStatusCode.Forbidden, PostAsync(owner, mint, origin: null));
        await AssertStatusAsync(HttpStatusCode.Forbidden, PostAsync(owner, mint, origin: "https://other.test"));
        using var tokenResponse = await PostAsync(owner, "/api/auth/devices/token", body: new { name = "Test capture device" });
        Assert.Equal(HttpStatusCode.OK, tokenResponse.StatusCode);
        var token = await tokenResponse.Content.ReadFromJsonAsync<DeviceGrant>(TestCancellation);
        using (var device = CreateClient(app))
        {
            device.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Assert.IsType<DeviceGrant>(token).Token);
            await AssertStatusAsync(HttpStatusCode.Unauthorized, PostAsync(device, mint));
        }

        var link = await IssueAsync(owner, "snapshot", id);
        using var http = CreateClient(app, origin: "http://violet.test");
        http.DefaultRequestHeaders.Add("X-Forwarded-Proto", "https");
        await AssertStatusAsync(HttpStatusCode.Forbidden, PostAsync(http, mint));
        await AssertStatusAsync(HttpStatusCode.Forbidden, http.GetAsync(link, TestCancellation));
        await AssertStatusAsync(HttpStatusCode.Forbidden, guest.GetAsync(new Uri(new Uri("https://other.test"), link), TestCancellation));
        await AssertStatusAsync(HttpStatusCode.NoContent, PostAsync(owner, "/api/auth/logout"));
        await AssertStatusAsync(HttpStatusCode.Unauthorized, PostAsync(owner, mint));
    }

    /// <summary>An absent, malformed or placeholder key disables issuance and rejects a correctly shaped link.</summary>
    [Theory]
    [InlineData(null)]
    [InlineData("short-key")]
    [InlineData("0000000000000000000000000000000000000000000000000000000000000000")]
    public async Task MissingOrInvalidSigningKeyFailsClosed(string? key)
    {
        await using var host = await ResourceHost.CreateAsync();
        var id = Guid.NewGuid();
        await host.AddSnapshotAsync(id);
        await using var app = host.CreateApp(key);
        using var owner = await SignInAsync(app);
        using var guest = CreateClient(app);
        var link = host.Sign("snapshot", $"/api/snapshots/{id:D}/raw", id, host.Clock.GetUtcNow().ToUnixTimeSeconds() + 60);
        await AssertStatusAsync(HttpStatusCode.ServiceUnavailable, PostAsync(owner, $"/api/auth/signed-links/snapshot/{id:D}"));
        await AssertStatusAsync(HttpStatusCode.Unauthorized, guest.GetAsync(link, TestCancellation));
    }

    /// <summary>Even a valid media signature cannot retrieve a type outside the raster allowlist.</summary>
    [Fact]
    public async Task DisallowedMediaTypeIsNotIssuedOrServed()
    {
        await using var host = await ResourceHost.CreateAsync();
        var id = Guid.NewGuid();
        await host.AddAssetAsync(id, "<svg xmlns=\"http://www.w3.org/2000/svg\"/>"u8.ToArray(), "image/svg+xml");
        await using var app = host.CreateApp(host.Key);
        using var owner = await SignInAsync(app);
        using var guest = CreateClient(app);
        var link = host.Sign("media", $"/api/media/{id:D}/raw", id, host.Clock.GetUtcNow().ToUnixTimeSeconds() + 60);
        await AssertStatusAsync(HttpStatusCode.NotFound, PostAsync(owner, $"/api/auth/signed-links/media/{id:D}"));
        await AssertStatusAsync(HttpStatusCode.NotFound, guest.GetAsync(link, TestCancellation));
    }

    /// <summary>Checks the safety policies without following any page content.</summary>
    private static void AssertHeaders(HttpResponseMessage response, string csp)
    {
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Equal("no-referrer", Assert.Single(response.Headers.GetValues("Referrer-Policy")));
        Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
        Assert.Equal(csp, Assert.Single(response.Headers.GetValues("Content-Security-Policy")));
        Assert.False(response.Headers.Contains("Set-Cookie"));
    }

    /// <summary>Uses logical HTTPS and opts into cookies only for tests that sign in.</summary>
    private static HttpClient CreateClient(WebApplicationFactory<Program> app, bool cookies = false, string origin = Origin) =>
        app.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri(origin), HandleCookies = cookies });

    /// <summary>Signs in through the password endpoint to obtain a real owner session.</summary>
    private static async Task<HttpClient> SignInAsync(WebApplicationFactory<Program> app)
    {
        var client = CreateClient(app, cookies: true);
        await AssertStatusAsync(HttpStatusCode.NoContent, PostAsync(client, "/api/auth/login", body: new { password = Password }));
        return client;
    }

    /// <summary>Posts to the configured origin unless testing a different or absent Origin header.</summary>
    private static async Task<HttpResponseMessage> PostAsync(HttpClient client, string path, string? origin = Origin, object? body = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = body is null ? null : JsonContent.Create(body) };
        if (origin is not null)
        {
            request.Headers.Add("Origin", origin);
        }
        return await client.SendAsync(request, TestCancellation);
    }

    /// <summary>Obtains a link through the owner endpoint and checks that the response cannot be cached.</summary>
    private static async Task<string> IssueAsync(HttpClient owner, string kind, Guid id)
    {
        using var response = await PostAsync(owner, $"/api/auth/signed-links/{kind}/{id:D}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Equal("no-referrer", Assert.Single(response.Headers.GetValues("Referrer-Policy")));
        return Assert.IsType<SignedLink>(await response.Content.ReadFromJsonAsync<SignedLink>(TestCancellation)).Url;
    }

    /// <summary>Reads the URL from the minting response.</summary>
    private sealed record SignedLink(string Url);

    /// <summary>Reads the issued device credential to test that it is not an owner session.</summary>
    private sealed record DeviceGrant(string Token);

    /// <summary>Isolates the owner, content rows, signing key and blob directory from other tests.</summary>
    private sealed class ResourceHost(OwnerBootstrapTestDatabase database) : IAsyncDisposable
    {
        private readonly TestBlobDirectory storage = new();
        internal AuthClock Clock { get; } = new();
        internal string Key { get; } = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));

        /// <summary>Uses a separate migrated schema for each test.</summary>
        internal static async Task<ResourceHost> CreateAsync() => new(await OwnerBootstrapTestDatabase.CreateAsync());

        /// <summary>Configures the real API with this test's storage and clock.</summary>
        internal WebApplicationFactory<Program> CreateApp(string? key) =>
            Create(database, Clock, blobRoot: storage.Path).WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, config) =>
                config.AddInMemoryCollection(new Dictionary<string, string?> { ["SignedLinks:SigningKey"] = key })));

        /// <summary>Writes a compressed archive and associates it with a Vault webpage.</summary>
        internal async Task AddSnapshotAsync(Guid id)
        {
            await using var db = database.CreateContext();
            using var bytes = new MemoryStream(Encoding.UTF8.GetBytes(Html));
            db.Items.Add(new Item
            {
                Id = id,
                Kind = ItemKind.Webpage,
                Tier = StorageTier.Vault,
                CapturedAt = Clock.GetUtcNow(),
                HtmlSnapshotBlob = await storage.OpenStore().WriteAsync(bytes, BlobEncoding.ZstandardHtml, cancellationToken: TestCancellation),
            });
            await db.SaveChangesAsync(TestCancellation);
        }

        /// <summary>Stores original bytes under an asset ID; the caller can set a disallowed MIME type.</summary>
        internal async Task AddAssetAsync(Guid id, byte[] bytes, string mimeType)
        {
            await using var db = database.CreateContext();
            using var stream = new MemoryStream(bytes);
            db.Assets.Add(new Asset
            {
                Id = id,
                MimeType = mimeType,
                ByteSize = bytes.Length,
                Width = 1,
                Height = 1,
                Sha256 = await storage.OpenStore().WriteAsync(stream, cancellationToken: TestCancellation),
            });
            await db.SaveChangesAsync(TestCancellation);
        }

        /// <summary>Computes a link independently from the documented signing format.</summary>
        internal string Sign(string kind, string path, Guid id, long expiry)
        {
            var message = Encoding.ASCII.GetBytes(FormattableString.Invariant($"{kind}:{id:D}:{expiry}"));
            var signature = Convert.ToHexStringLower(HMACSHA256.HashData(Convert.FromHexString(Key), message));
            return FormattableString.Invariant($"{path}?exp={expiry}&sig={signature}");
        }

        /// <inheritdoc />
        public async ValueTask DisposeAsync()
        {
            using (storage)
            {
                await database.DisposeAsync();
            }
        }
    }
}
