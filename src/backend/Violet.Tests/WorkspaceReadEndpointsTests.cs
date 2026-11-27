using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Violet.Infrastructure.Enrichment;
using Violet.Infrastructure.Persistence;
using Violet.Infrastructure.Persistence.Entities;
using Xunit;
using static Violet.Tests.OwnerAuthTestHost;

namespace Violet.Tests;

/// <summary>Exercises immediate lexical recall and live notifications through the owner workspace routes.</summary>
public sealed class WorkspaceReadEndpointsTests(ITestOutputHelper output)
{
    private const string StreamPath = "/api/events/stream";
    private const string SearchPath = "/api/search";
    private const string VaultHtml = "<!DOCTYPE html><html><body>Fixture</body></html>";

    /// <summary>Capture and keyword recall can finish while a real handler is blocked on its input.</summary>
    [Fact]
    public async Task LexicalSearchFindsCommittedCaptureInUnderOneSecondWhileEnrichmentIsBlocked()
    {
        await using var database = await OwnerBootstrapTestDatabase.CreateAsync();
        using var blobs = new TestBlobDirectory();
        var deep = new PassGate();
        var local = new PassGate();
        await using var app = Create(database, blobRoot: blobs.Path).WithWebHostBuilder(builder => builder.ConfigureServices(services =>
        {
            services.AddKeyedScoped<IEnrichmentPassHandler>(EnrichmentPass.Deep, (provider, _) =>
                new BlockingDeepPass(provider.GetRequiredService<VioletDbContext>(), deep));
            services.AddKeyedScoped<IEnrichmentPassHandler>(EnrichmentPass.Local, (provider, _) =>
                new BlockingLocalPass(provider.GetRequiredService<VioletDbContext>(), local));
        }));
        using var owner = new Browser(app);
        using var client = CreateReadClient(app);
        var (session, bearer) = await SignInAndPairAsync(owner);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestCancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        using var response = await GetAsync(client, StreamPath, session, timeout.Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/event-stream", response.Content.Headers.ContentType?.MediaType);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.False(response.Headers.Contains("Access-Control-Allow-Origin"));
        using var stream = new StreamReader(await response.Content.ReadAsStreamAsync(timeout.Token));
        Assert.Equal(": connected", await ReadFrameAsync(stream, timeout.Token));
        Assert.Empty(await SearchAsync(client, session, "missing", timeout.Token));

        var capture = await CaptureWebpageAsync(client, bearer, "https://recall.test/sundial-atlas", "Vault", timeout.Token);
        var stopwatch = Stopwatch.StartNew();
        Assert.Equal(capture, Assert.Single(await SearchAsync(client, session, "chiaroscuro", timeout.Token)));
        stopwatch.Stop();
        output.WriteLine($"Immediate keyword search: {stopwatch.Elapsed.TotalMilliseconds:F1} ms");
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(1), $"Immediate keyword search took {stopwatch.Elapsed}.");
        Assert.Equal(capture, await deep.Started.Task.WaitAsync(timeout.Token));
        stopwatch.Restart();
        Assert.Equal(capture, Assert.Single(await SearchAsync(client, session, "sundial", timeout.Token)));
        stopwatch.Stop();
        output.WriteLine($"Keyword search while Deep was blocked: {stopwatch.Elapsed.TotalMilliseconds:F1} ms");
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(1), $"Keyword search during the blocked pass took {stopwatch.Elapsed}.");
        Assert.Equal($"event: item-captured\ndata: {{\"itemId\":\"{capture:D}\"}}", await ReadFrameAsync(stream, timeout.Token));

        await using var db = database.CreateContext();
        Assert.Null(await ReadNotesAsync(db, capture, timeout.Token));
        foreach (var term in new[] { "catalogue", "recall.test", "https://recall.test/sundial-atlas" })
        {
            Assert.Equal(capture, Assert.Single(await SearchAsync(client, session, term, timeout.Token)));
        }
        var tag = new Tag { Id = Guid.NewGuid(), Name = "woodcut" };
        db.AddRange(tag, new ItemTag { ItemId = capture, TagId = tag.Id, Source = TagSource.Manual },
            new ItemTag { ItemId = capture, TagId = tag.Id, Source = TagSource.Ai });
        await db.SaveChangesAsync(timeout.Token);
        Assert.Equal(capture, Assert.Single(await SearchAsync(client, session, "woodcut", timeout.Token)));
        Assert.Empty(await SearchAsync(client, session, "-sundial", timeout.Token));
        using var invalidQuery = await GetAsync(client, SearchPath + "?q=atlas&q=other", session, timeout.Token);
        Assert.Equal(HttpStatusCode.BadRequest, invalidQuery.StatusCode);

        var image = await CaptureImageAsync(client, bearer, "https://recall.test/linocut.png", "Stream", CreatePng(), timeout.Token);
        Assert.Equal($"event: item-captured\ndata: {{\"itemId\":\"{image:D}\"}}", await ReadFrameAsync(stream, timeout.Token));
        var asset = await local.Started.Task.WaitAsync(timeout.Token);
        stopwatch.Restart();
        Assert.Equal(image, Assert.Single(await SearchAsync(client, session, "linocut", timeout.Token)));
        stopwatch.Stop();
        output.WriteLine($"Keyword search while Local and Deep were blocked: {stopwatch.Elapsed.TotalMilliseconds:F1} ms");
        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(1), $"Image keyword search during blocked passes took {stopwatch.Elapsed}.");
        local.Release.TrySetResult();
        Assert.Equal($"event: local-enrichment-completed\ndata: {{\"assetId\":\"{asset:D}\"}}", await ReadFrameAsync(stream, timeout.Token));
        Assert.Equal("carved block", await db.Assets.Where(row => row.Id == asset).Select(row => row.OcrText).SingleAsync(timeout.Token));
        Assert.Null(await ReadNotesAsync(db, capture, timeout.Token));

        deep.Release.TrySetResult();
        Assert.Equal($"event: deep-enrichment-completed\ndata: {{\"itemId\":\"{capture:D}\"}}", await ReadFrameAsync(stream, timeout.Token));
        Assert.Equal("aquatint", await ReadNotesAsync(db, capture, timeout.Token));
        Assert.Equal(capture, Assert.Single(await SearchAsync(client, session, "aquatint", timeout.Token)));
    }

    /// <summary>A queue write failure rolls back capture metadata and emits no live event.</summary>
    [Fact]
    public async Task FailedEnqueueLeavesNoSearchHitOrCaptureEvent()
    {
        await using var database = await OwnerBootstrapTestDatabase.CreateAsync();
        using var blobs = new TestBlobDirectory();
        await using var app = Create(database, blobRoot: blobs.Path);
        using var owner = new Browser(app);
        using var client = CreateReadClient(app);
        var (session, bearer) = await SignInAndPairAsync(owner);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestCancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using var response = await GetAsync(client, StreamPath, session, timeout.Token);
        using var stream = new StreamReader(await response.Content.ReadAsStreamAsync(timeout.Token));
        Assert.Equal(": connected", await ReadFrameAsync(stream, timeout.Token));

        await using var db = database.CreateContext();
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE enrichment_jobs ADD CONSTRAINT reject_test_enqueue CHECK (state <> 'Pending')", timeout.Token);
        var failure = await Assert.ThrowsAsync<PostgresException>(() => CaptureWebpageAsync(client, bearer,
            "https://atomic.test/rolledback", "Vault", timeout.Token));
        Assert.Equal(PostgresErrorCodes.CheckViolation, failure.SqlState);
        Assert.Empty(await SearchAsync(client, session, "rolledback", timeout.Token));
        Assert.False(await db.EnrichmentJobs.AnyAsync(timeout.Token));

        await db.Database.ExecuteSqlRawAsync("ALTER TABLE enrichment_jobs DROP CONSTRAINT reject_test_enqueue", timeout.Token);
        var item = await CaptureWebpageAsync(client, bearer, "https://atomic.test/committed", "Vault", timeout.Token);
        Assert.Equal($"event: item-captured\ndata: {{\"itemId\":\"{item:D}\"}}", await ReadFrameAsync(stream, timeout.Token));
    }

    /// <summary>Workspace reads enforce the same HTTPS origin and only accept a live owner cookie.</summary>
    [Fact]
    public async Task WorkspaceReadsRejectDeviceTokensAndWrongTransportAndDisconnectOnLogout()
    {
        await using var database = await OwnerBootstrapTestDatabase.CreateAsync();
        using var blobs = new TestBlobDirectory();
        await using var app = Create(database, blobRoot: blobs.Path);
        using var owner = new Browser(app);
        using var otherOwner = new Browser(app);
        using var client = CreateReadClient(app);
        var (session, bearer) = await SignInAndPairAsync(owner);
        await AssertStatusAsync(HttpStatusCode.NoContent, otherOwner.PostAsync("/login", new { password = Password }));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestCancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        foreach (var route in new[] { StreamPath, SearchPath + "?q=atlas" })
        {
            await AssertStatusAsync(HttpStatusCode.Unauthorized, GetAsync(client, route, null, timeout.Token, bearer: bearer));
            await AssertStatusAsync(HttpStatusCode.Forbidden, GetAsync(client, route, session, timeout.Token, origin: "https://other.test"));
            await AssertStatusAsync(HttpStatusCode.Forbidden, GetAsync(client, "http://violet.test" + route, session, timeout.Token));
            await AssertStatusAsync(HttpStatusCode.Forbidden, GetAsync(client, "https://violet.test:444" + route, session, timeout.Token));
        }
        using var closedResponse = await GetAsync(client, StreamPath, session, timeout.Token);
        using var activeResponse = await GetAsync(client, StreamPath, otherOwner[SessionCookie], timeout.Token);
        using var closed = new StreamReader(await closedResponse.Content.ReadAsStreamAsync(timeout.Token));
        using var active = new StreamReader(await activeResponse.Content.ReadAsStreamAsync(timeout.Token));
        Assert.Equal(": connected", await ReadFrameAsync(closed, timeout.Token));
        Assert.Equal(": connected", await ReadFrameAsync(active, timeout.Token));
        await AssertStatusAsync(HttpStatusCode.NoContent, owner.PostAsync("/logout"));
        using var rejected = await GetAsync(client, StreamPath, session, timeout.Token);
        Assert.Equal(HttpStatusCode.Unauthorized, rejected.StatusCode);
        Assert.Contains(rejected.Headers.GetValues("Set-Cookie"), value => value.StartsWith(SessionCookie + "=;", StringComparison.Ordinal));

        var url = "https://workspace.test/promote";
        var item = await CaptureWebpageAsync(client, bearer, url, "Stream", timeout.Token);
        Assert.Equal($"event: item-captured\ndata: {{\"itemId\":\"{item:D}\"}}", await ReadFrameAsync(active, timeout.Token));
        Assert.Null(await closed.ReadLineAsync(timeout.Token));
        Assert.Equal(item, await CaptureWebpageAsync(client, bearer, url, "Vault", timeout.Token));
        Assert.Equal($"event: item-promoted\ndata: {{\"itemId\":\"{item:D}\"}}", await ReadFrameAsync(active, timeout.Token));
        await using var db = database.CreateContext();
        var pending = await db.EnrichmentJobs.SingleAsync(job => job.ItemId == item, timeout.Token);
        Assert.Equal((EnrichmentPass.Deep, EnrichmentJobState.Pending, 0), (pending.Pass, pending.State, pending.AttemptCount));
    }

    /// <summary>
    /// The owner's cookie reads a Vault page's stored screenshot only when its verified bytes are PNG or WebP, under private
    /// headers. Anything else, including a missing file, is not found.
    /// </summary>
    [Fact]
    public async Task ScreenshotRouteServesOnlyVerifiedPngOrWebpToTheOwner()
    {
        await using var database = await OwnerBootstrapTestDatabase.CreateAsync();
        using var blobs = new TestBlobDirectory();
        await using var app = Create(database, blobRoot: blobs.Path);
        using var owner = new Browser(app);
        using var client = CreateReadClient(app);
        var (session, bearer) = await SignInAndPairAsync(owner);
        var token = TestCancellation;
        var png = CreatePng();
        var webp = TestRasters.Webp(TestRasters.Solid(4, 4, 20, 90, 140));
        var store = blobs.OpenStore();
        async Task<string> StoreAsync(byte[] bytes)
        {
            using var stream = new MemoryStream(bytes);
            return await store.WriteAsync(stream, cancellationToken: token);
        }
        var pngPage = Guid.NewGuid();
        var webpPage = Guid.NewGuid();
        var textPage = Guid.NewGuid();
        var streamPage = Guid.NewGuid();
        var imageItem = Guid.NewGuid();
        var missingFilePage = Guid.NewGuid();
        var bareVaultPage = Guid.NewGuid();
        await using (var db = database.CreateContext())
        {
            Item VaultPage(Guid id, string? visual) => new()
            {
                Id = id,
                Kind = ItemKind.Webpage,
                Tier = StorageTier.Vault,
                CapturedAt = DateTimeOffset.UtcNow,
                VisualSnapshotBlob = visual,
            };
            db.AddRange(VaultPage(pngPage, await StoreAsync(png)), VaultPage(webpPage, await StoreAsync(webp)),
                VaultPage(textPage, await StoreAsync(Encoding.UTF8.GetBytes("<svg onload=alert(1)>"))),
                new Item
                {
                    Id = streamPage,
                    Kind = ItemKind.Webpage,
                    Tier = StorageTier.Stream,
                    CapturedAt = DateTimeOffset.UtcNow,
                    ExpiresAt = DateTimeOffset.UtcNow.AddDays(30),
                },
                new Item
                {
                    Id = imageItem,
                    Kind = ItemKind.Image,
                    Tier = StorageTier.Vault,
                    CapturedAt = DateTimeOffset.UtcNow,
                },
                VaultPage(missingFilePage, new string('d', 64)), VaultPage(bareVaultPage, null));
            await db.SaveChangesAsync(token);
        }

        foreach (var (id, expected, contentType) in new[] { (pngPage, png, "image/png"), (webpPage, webp, "image/webp") })
        {
            using var response = await GetAsync(client, $"/api/library/items/{id}/screenshot", session, token);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(contentType, response.Content.Headers.ContentType?.MediaType);
            Assert.Equal(expected, await response.Content.ReadAsByteArrayAsync(token));
            Assert.True(response.Headers.CacheControl?.NoStore);
            Assert.Equal("no-referrer", Assert.Single(response.Headers.GetValues("Referrer-Policy")));
            Assert.Equal("same-origin", Assert.Single(response.Headers.GetValues("Cross-Origin-Resource-Policy")));
            Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
            Assert.Equal("sandbox; default-src 'none'", Assert.Single(response.Headers.GetValues("Content-Security-Policy")));
        }
        foreach (var id in new[] { textPage, streamPage, imageItem, missingFilePage, bareVaultPage, Guid.NewGuid() })
        {
            await AssertStatusAsync(HttpStatusCode.NotFound, GetAsync(client, $"/api/library/items/{id}/screenshot", session, token));
        }

        var route = $"/api/library/items/{pngPage}/screenshot";
        await AssertStatusAsync(HttpStatusCode.Unauthorized, GetAsync(client, route, null, token));
        await AssertStatusAsync(HttpStatusCode.Unauthorized, GetAsync(client, route, null, token, bearer: bearer));
        await AssertStatusAsync(HttpStatusCode.Forbidden, GetAsync(client, route, session, token, origin: "https://other.test"));
        await AssertStatusAsync(HttpStatusCode.Forbidden, GetAsync(client, "http://violet.test" + route, session, token));
    }

    /// <summary>Streams use the trusted single-hop forwarded scheme, never a forwarded Host.</summary>
    [Fact]
    public async Task StreamAcceptsHttpsOnlyFromTheConfiguredProxyAndPublicHost()
    {
        await using var database = await OwnerBootstrapTestDatabase.CreateAsync();
        await using var trusted = Create(database, proxy: "127.0.0.1");
        trusted.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
        await using var untrusted = Create(database, proxy: "192.0.2.12");
        untrusted.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
        using var owner = new Browser(trusted.CreateClient());
        (string Name, string Value)[] proxy = [("Host", "violet.test"), ("X-Forwarded-For", "198.51.100.25"), ("X-Forwarded-Proto", "https")];
        await AssertStatusAsync(HttpStatusCode.NoContent, owner.PostAsync("/login", new { password = Password }, Origin, proxy));
        using var trustedClient = trusted.CreateClient();
        using var untrustedClient = untrusted.CreateClient();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestCancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        await AssertStatusAsync(HttpStatusCode.Forbidden, GetAsync(untrustedClient, StreamPath, owner[SessionCookie], timeout.Token, headers: proxy));
        await AssertStatusAsync(HttpStatusCode.Forbidden, GetAsync(trustedClient, StreamPath, owner[SessionCookie], timeout.Token,
            headers: [("Host", "wrong.test"), .. proxy.Skip(1), ("X-Forwarded-Host", "violet.test")]));
        using var response = await GetAsync(trustedClient, StreamPath, owner[SessionCookie], timeout.Token, headers: proxy);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var stream = new StreamReader(await response.Content.ReadAsStreamAsync(timeout.Token));
        Assert.Equal(": connected", await ReadFrameAsync(stream, timeout.Token));
    }

    /// <summary>The stream cap applies per process and does not hold the login concurrency permits.</summary>
    [Fact]
    public async Task StreamAdmissionIsBoundedWithoutBlockingOwnerReads()
    {
        await using var database = await OwnerBootstrapTestDatabase.CreateAsync();
        await using var app = Create(database);
        using var owner = new Browser(app);
        await AssertStatusAsync(HttpStatusCode.NoContent, owner.PostAsync("/login", new { password = Password }));
        using var client = CreateReadClient(app);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestCancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var streams = new List<HttpResponseMessage>();
        try
        {
            for (var slot = 0; slot < 16; slot++)
            {
                var stream = await GetAsync(client, StreamPath, owner[SessionCookie], timeout.Token);
                streams.Add(stream);
                Assert.Equal(HttpStatusCode.OK, stream.StatusCode);
            }
            using var rejected = await GetAsync(client, StreamPath, owner[SessionCookie], timeout.Token);
            Assert.Equal(HttpStatusCode.TooManyRequests, rejected.StatusCode);
            Assert.NotNull(rejected.Headers.RetryAfter);
            Assert.Empty(await SearchAsync(client, owner[SessionCookie]!, "atlas", timeout.Token));
        }
        finally
        {
            foreach (var stream in streams)
            {
                stream.Dispose();
            }
        }
    }

    /// <summary>A burst of owner reads, like a library page loading its thumbnails, is served without throttling.</summary>
    [Fact]
    public async Task ConcurrentOwnerReadsAreNotThrottled()
    {
        await using var database = await OwnerBootstrapTestDatabase.CreateAsync();
        await using var app = Create(database);
        using var owner = new Browser(app);
        await AssertStatusAsync(HttpStatusCode.NoContent, owner.PostAsync("/login", new { password = Password }));
        using var client = CreateReadClient(app);
        var session = owner[SessionCookie]!;
        var searches = Enumerable.Range(0, 24).Select(_ => SearchAsync(client, session, "atlas", TestCancellation));
        Assert.All(await Task.WhenAll(searches), Assert.Empty);
    }

    /// <summary>Authenticates separate owners and capture clients without implicit cookies.</summary>
    internal static async Task<(string Session, string Bearer)> SignInAndPairAsync(Browser owner)
    {
        await AssertStatusAsync(HttpStatusCode.NoContent, owner.PostAsync("/login", new { password = Password }));
        using var response = await owner.PostAsync("/devices/token", new { name = "Capture fixture" });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var grant = await response.Content.ReadFromJsonAsync<JsonElement>(TestCancellation);
        return (Assert.IsType<string>(owner[SessionCookie]), grant.GetProperty("token").GetString()!);
    }

    /// <summary>Captures a page with independent title, URL and text keywords.</summary>
    internal static async Task<Guid> CaptureWebpageAsync(HttpClient client, string bearer, string url, string tier, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/ingest/webpage")
        {
            Content = JsonContent.Create(new
            {
                tier,
                url,
                title = "Chiaroscuro archive",
                readableMarkdown = "# Catalogue of drawings",
                htmlSnapshot = tier == "Vault" ? VaultHtml : null,
            }),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        using var response = await client.SendAsync(request, cancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var item = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
        return item.GetProperty("id").GetGuid();
    }

    /// <summary>Creates a raster upload for real image capture.</summary>
    internal static byte[] CreatePng() => TestRasters.Png(TestRasters.Solid(12, 12, 90, 41, 95));

    /// <summary>Uploads an image using only the scoped capture bearer.</summary>
    internal static async Task<Guid> CaptureImageAsync(HttpClient client, string bearer, string url, string tier, byte[] bytes,
        CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/ingest/image") { Content = JsonContent.Create(new { tier, url, bytes }) };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        using var response = await client.SendAsync(request, cancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken)).GetProperty("id").GetGuid();
    }

    /// <summary>Reads committed notes without reusing a previously tracked entity.</summary>
    internal static Task<string?> ReadNotesAsync(VioletDbContext db, Guid itemId, CancellationToken cancellationToken) =>
        db.Items.Where(item => item.Id == itemId).Select(item => item.Notes).SingleAsync(cancellationToken);

    /// <summary>Creates a direct HTTPS test client with credentials attached only by the test.</summary>
    internal static HttpClient CreateReadClient(WebApplicationFactory<Program> app) => app.CreateClient(new WebApplicationFactoryClientOptions
    {
        BaseAddress = new Uri(Origin),
        HandleCookies = false,
    });

    /// <summary>Fetches response headers without consuming an unbounded SSE response body.</summary>
    internal static async Task<HttpResponseMessage> GetAsync(HttpClient client, string path, string? session,
        CancellationToken cancellationToken, string? origin = null, string? bearer = null, (string Name, string Value)[]? headers = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        if (session is not null)
        {
            request.Headers.Add("Cookie", $"{SessionCookie}={session}");
        }
        if (origin is not null)
        {
            request.Headers.Add("Origin", origin);
        }
        if (bearer is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        }
        foreach (var (name, value) in headers ?? [])
        {
            request.Headers.Add(name, value);
        }
        return await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
    }

    /// <summary>Reads event lines through the SSE frame terminator.</summary>
    private static async Task<string> ReadFrameAsync(StreamReader stream, CancellationToken cancellationToken)
    {
        var lines = new List<string>();
        while (await stream.ReadLineAsync(cancellationToken) is { Length: > 0 } line)
        {
            lines.Add(line);
        }
        return string.Join('\n', lines);
    }

    /// <summary>Runs the owner search as a browser would and reads the ordered capture IDs.</summary>
    private static async Task<Guid[]> SearchAsync(HttpClient client, string session, string term, CancellationToken cancellationToken)
    {
        using var response = await GetAsync(client, $"{SearchPath}?q={Uri.EscapeDataString(term)}", session, cancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var hits = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
        return [.. hits.EnumerateArray().Select(hit => hit.GetProperty("id").GetGuid())];
    }

    /// <summary>Coordinates the test with the background pass without a fixed delay.</summary>
    private sealed class PassGate
    {
        /// <summary>Completes with the target ID once the handler has begun executing.</summary>
        internal TaskCompletionSource<Guid> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Lets the test hold the handler inside its pass until released.</summary>
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>Stages a searchable note only after the test releases the pass.</summary>
    private sealed class BlockingDeepPass(VioletDbContext db, PassGate gate) : IEnrichmentPassHandler
    {
        /// <inheritdoc />
        public async Task StageOutputAsync(Guid targetId, CancellationToken cancellationToken)
        {
            var item = await db.Items.SingleAsync(item => item.Id == targetId, cancellationToken);
            gate.Started.TrySetResult(targetId);
            await gate.Release.Task.WaitAsync(cancellationToken);
            item.Notes = "aquatint";
        }
    }

    /// <summary>Stages asset output independently of the Deep pass.</summary>
    private sealed class BlockingLocalPass(VioletDbContext db, PassGate gate) : IEnrichmentPassHandler
    {
        /// <inheritdoc />
        public async Task StageOutputAsync(Guid targetId, CancellationToken cancellationToken)
        {
            var asset = await db.Assets.SingleAsync(asset => asset.Id == targetId, cancellationToken);
            gate.Started.TrySetResult(targetId);
            await gate.Release.Task.WaitAsync(cancellationToken);
            asset.OcrText = "carved block";
        }
    }
}
