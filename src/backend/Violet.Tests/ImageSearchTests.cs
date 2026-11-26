using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;
using Violet.Infrastructure.Ingestion;
using Violet.Infrastructure.Persistence;
using Violet.Infrastructure.Search;
using Xunit;
using static Violet.Tests.LocalEnrichmentTests;
using static Violet.Tests.OwnerAuthTestHost;
using static Violet.Tests.WorkspaceReadEndpointsTests;

namespace Violet.Tests;

/// <summary>Exercises both owner image search routes against PostgreSQL and the pinned vision encoder.</summary>
[Collection("Local model inference")]
public sealed class ImageSearchTests(ITestOutputHelper output)
{
    private const string UploadPath = "/api/search/image";
    private const string SourceUrl = "https://fixtures.test/orchard";
    private const int MaxUploadBytes = 8 * 1024 * 1024;
    private static readonly string[] ExpectedUploadMatchKinds = ["Exact", "Exact", "NearDuplicate", "Visual", "Visual"];
    private static readonly string[] ExpectedOfflineMatchKinds = ["Exact", "NearDuplicate"];
    private static readonly string[] InvalidFilters = ["tier=Vault&tier=Stream", "tier=Other", "media=", "media=Pages"];

    /// <summary>Ranks a shared exact image and its recompression ahead of a SigLIP-only match on both routes.</summary>
    [Fact]
    public async Task StoredAndUploadedImageSearchRankExactThenRecompressedThenVisual()
    {
        var models = Environment.GetEnvironmentVariable("VIOLET_TEST_LOCAL_MODELS");
        Assert.SkipUnless(!string.IsNullOrWhiteSpace(models), "Set VIOLET_TEST_LOCAL_MODELS to the verified local model directory.");
        await using var database = await OwnerBootstrapTestDatabase.CreateAsync();
        using var blobs = new TestBlobDirectory();
        await using var app = Create(database, blobRoot: blobs.Path).WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?> { ["LocalEnrichment:ModelDirectory"] = models })));
        using var owner = new Browser(app);
        using var client = CreateReadClient(app);
        await AssertStatusAsync(HttpStatusCode.NoContent, owner.PostAsync("/login", new { password = Password }));
        var session = Assert.IsType<string>(owner[SessionCookie]);
        var token = TestCancellation;
        await using var scope = app.Services.CreateAsyncScope();
        var capture = scope.ServiceProvider.GetRequiredService<CaptureService>();
        var apple = await ReadFixtureAsync("apple.png", token);
        var recompressed = await RecompressAsync(apple, 8, token);
        using var cropped = Image.Load<Rgba32>(apple);
        cropped.Mutate(operation => operation.Crop(new Rectangle(38, 28, 158, 176)).Flip(FlipMode.Horizontal));
        using var cropBytes = new MemoryStream();
        await cropped.SaveAsPngAsync(cropBytes, token);
        var sourcePage = (await capture.SaveWebpageAsync(new WebpageCaptureRequest("Stream", SourceUrl, null, null,
            "Orchard", null, [new(null, apple, "Embedded", null), new(null, apple, "Viewport", null),
                new(null, recompressed, "Embedded", null)], null, null), token)).Id;
        var original = await SaveImageAsync(capture, "Stream", "original", apple, token, SourceUrl);
        var near = await SaveImageAsync(capture, "Vault", "recompressed", recompressed, token);
        var broader = await SaveImageAsync(capture, "Stream", "closeup", cropBytes.ToArray(), token, "https://uncaptured.test/fruit");
        var distractor = await SaveImageAsync(capture, "Stream", "unrelated", await ReadFixtureAsync("catalogue.png", token), token);
        await using var db = database.CreateContext();
        using var localDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        localDeadline.CancelAfter(TimeSpan.FromSeconds(45));
        await WaitForLocalJobsAsync(db, 4, localDeadline.Token);
        var favorite = await db.Items.SingleAsync(item => item.Id == broader, token);
        favorite.IsFavorite = true;
        await db.SaveChangesAsync(token);

        var exactHits = new[] { sourcePage, original }.Order().ToArray();
        var uploadHits = await ReadHitsAsync(UploadAsync(client, session, apple));
        output.WriteLine(string.Join('\n', uploadHits.Select(hit => $"{hit.CanonicalUrl}: {hit.MatchKind}, Hamming {hit.HammingDistance}, cosine {hit.CosineSimilarity:F4}")));
        Assert.Equal(new[] { exactHits[0], exactHits[1], near, broader, distractor }, uploadHits.Select(hit => hit.Id));
        Assert.Equal(ExpectedUploadMatchKinds, uploadHits.Select(hit => hit.MatchKind));
        Assert.All(uploadHits[..2], hit => Assert.Equal(0, hit.HammingDistance));
        var nearHit = uploadHits[2];
        var visualHit = uploadHits[3];
        Assert.InRange(nearHit.HammingDistance!.Value, 0, 8);
        Assert.True(visualHit.HammingDistance > 8);
        Assert.InRange(visualHit.CosineSimilarity!.Value, 0.5, 1);
        Assert.True(visualHit.CosineSimilarity > nearHit.CosineSimilarity);
        Assert.True(visualHit.CosineSimilarity > uploadHits[4].CosineSimilarity);
        var originalHit = Assert.Single(uploadHits, hit => hit.Id == original);
        var pageHit = Assert.Single(uploadHits, hit => hit.Id == sourcePage);
        Assert.Equal(new SearchPreview(originalHit.Preview.AssetId, 224, 224, true), pageHit.Preview);
        Assert.Equal((sourcePage, SourceUrl, pageHit.Preview), (originalHit.SourcePageId, originalHit.SourcePageUrl, originalHit.Preview));
        Assert.Equal((sourcePage, SourceUrl), (pageHit.SourcePageId, pageHit.SourcePageUrl));
        Assert.Equal((null, "https://uncaptured.test/fruit"), (visualHit.SourcePageId, visualHit.SourcePageUrl));

        var originalRoute = $"/api/items/{original:D}/similar";
        var storedHits = await ReadHitsAsync(GetAsync(client, originalRoute, session, token));
        Assert.Equal(new[] { sourcePage, near, broader, distractor }, storedHits.Select(hit => hit.Id));
        Assert.Equal(storedHits, await ReadHitsAsync(GetAsync(client, originalRoute, session, token)));
        Assert.Equal(near, Assert.Single(await ReadHitsAsync(GetAsync(client, originalRoute + "?tier=Vault&media=Images", session, token))).Id);
        Assert.Equal(sourcePage, Assert.Single(await ReadHitsAsync(GetAsync(client, originalRoute + "?tier=Stream&media=Webpages", session, token))).Id);
        Assert.Equal(broader, Assert.Single(await ReadHitsAsync(UploadAsync(client, session, apple,
            path: UploadPath + "?tier=Favorites&media=Images"))).Id);

        var pageRoute = $"/api/items/{sourcePage:D}/similar";
        await AssertStatusAsync(HttpStatusCode.NotFound, GetAsync(client, pageRoute, session, token));
        var fromPage = await ReadHitsAsync(GetAsync(client, pageRoute + $"?assetId={nearHit.Preview.AssetId:D}", session, token));
        Assert.Equal(near, fromPage[0].Id);
        Assert.Equal("Exact", fromPage[0].MatchKind);
        Assert.DoesNotContain(fromPage, hit => hit.Id == sourcePage);
        await AssertStatusAsync(HttpStatusCode.NotFound, GetAsync(client, pageRoute + $"?assetId={visualHit.Preview.AssetId:D}", session, token));
        await AssertStatusAsync(HttpStatusCode.NotFound, GetAsync(client, $"/api/items/{Guid.NewGuid():D}/similar", session, token));
        await AssertStatusAsync(HttpStatusCode.OK, GetAsync(client, $"/api/media/{pageHit.Preview.AssetId:D}/thumbnail", session, token));

        // A novel upload must not add a capture, a shared asset, a job, or a file.
        var filesBefore = Directory.GetFiles(blobs.Path, "*", SearchOption.AllDirectories).Order().ToArray();
        var ephemeral = await RecompressAsync(apple, 73, token);
        var jobCount = await db.EnrichmentJobs.CountAsync(token);
        Assert.Equal("NearDuplicate", (await ReadHitsAsync(UploadAsync(client, session, ephemeral, "image/jpeg")))[0].MatchKind);
        Assert.Equal((5, 4, jobCount), (await db.Items.CountAsync(token), await db.Assets.CountAsync(token), await db.EnrichmentJobs.CountAsync(token)));
        Assert.Equal(filesBefore, Directory.GetFiles(blobs.Path, "*", SearchOption.AllDirectories).Order());

        await using var offline = Create(database, blobRoot: blobs.Path);
        using var offlineClient = CreateReadClient(offline);
        Assert.Equal(storedHits, await ReadHitsAsync(GetAsync(offlineClient, originalRoute, session, token)));
        var offlineUpload = await ReadHitsAsync(UploadAsync(offlineClient, session, apple));
        Assert.Equal(new[] { exactHits[0], exactHits[1], near }, offlineUpload.Select(hit => hit.Id));
        Assert.All(offlineUpload, hit => Assert.Null(hit.CosineSimilarity));
    }

    /// <summary>Returns genuine duplicate matches without a query encoder or indexed visual vectors.</summary>
    [Fact]
    public async Task UnavailableModelLeavesExactAndNearDuplicatesSearchable()
    {
        await using var database = await OwnerBootstrapTestDatabase.CreateAsync();
        using var blobs = new TestBlobDirectory();
        await using var app = Create(database, blobRoot: blobs.Path);
        using var owner = new Browser(app);
        using var client = CreateReadClient(app);
        var (session, _) = await SignInAndPairAsync(owner);
        var token = TestCancellation;
        await using var scope = app.Services.CreateAsyncScope();
        var capture = scope.ServiceProvider.GetRequiredService<CaptureService>();
        var bytes = await ReadFixtureAsync("apple.png", token);
        var original = await SaveImageAsync(capture, "Stream", "original", bytes, token);
        var recompressed = await SaveImageAsync(capture, "Vault", "recompressed", await RecompressAsync(bytes, 65, token), token);
        await SaveImageAsync(capture, "Vault", "unrelated", await ReadFixtureAsync("car.png", token), token);

        var reverse = await ReadHitsAsync(UploadAsync(client, session, bytes));
        Assert.Equal(new[] { original, recompressed }, reverse.Select(hit => hit.Id));
        Assert.Equal(ExpectedOfflineMatchKinds, reverse.Select(hit => hit.MatchKind));
        Assert.All(reverse, hit => Assert.Null(hit.CosineSimilarity));
        var similar = await ReadHitsAsync(GetAsync(client, $"/api/items/{original:D}/similar", session, token));
        Assert.Equal(reverse[1], Assert.Single(similar));
    }

    /// <summary>Applies the owner transport check before decoding and rejects invalid or oversized uploads.</summary>
    [Fact]
    public async Task ImageSearchRejectsInvalidTransportFiltersAndBodies()
    {
        await using var database = await OwnerBootstrapTestDatabase.CreateAsync();
        await using var app = Create(database);
        using var owner = new Browser(app);
        using var client = CreateReadClient(app);
        var (session, bearer) = await SignInAndPairAsync(owner);
        var token = TestCancellation;
        var route = $"/api/items/{Guid.NewGuid():D}/similar";
        var image = await ReadFixtureAsync("apple.png", token);
        await AssertStatusAsync(HttpStatusCode.Unauthorized, GetAsync(client, route, null, token, bearer: bearer));
        await AssertStatusAsync(HttpStatusCode.Unauthorized, UploadAsync(client, null, [], bearer: bearer));
        await AssertStatusAsync(HttpStatusCode.Forbidden, UploadAsync(client, session, [], origin: null));
        await AssertStatusAsync(HttpStatusCode.Forbidden, UploadAsync(client, session, [], origin: "https://other.test"));
        await AssertStatusAsync(HttpStatusCode.Forbidden, UploadAsync(client, session, [], path: "http://violet.test" + UploadPath));
        await AssertStatusAsync(HttpStatusCode.Forbidden, GetAsync(client, route, session, token, origin: "https://other.test"));
        await AssertStatusAsync(HttpStatusCode.Forbidden, GetAsync(client, "https://violet.test:444" + route, session, token));
        foreach (var invalid in InvalidFilters)
        {
            await AssertStatusAsync(HttpStatusCode.BadRequest, GetAsync(client, route + "?" + invalid, session, token));
            await AssertStatusAsync(HttpStatusCode.BadRequest, UploadAsync(client, session, image, path: UploadPath + "?" + invalid));
        }
        await AssertStatusAsync(HttpStatusCode.BadRequest, GetAsync(client, route + "?assetId=broken", session, token));
        await AssertStatusAsync(HttpStatusCode.BadRequest, UploadAsync(client, session, []));
        await AssertStatusAsync(HttpStatusCode.BadRequest, UploadAsync(client, session, "corrupt"u8.ToArray()));
        await AssertStatusAsync(HttpStatusCode.BadRequest, UploadAsync(client, session, image, "image/jpeg"));
        await AssertStatusAsync(HttpStatusCode.UnsupportedMediaType, UploadAsync(client, session, image, "image/svg+xml"));
        await AssertStatusAsync(HttpStatusCode.RequestEntityTooLarge, UploadAsync(client, session, new byte[MaxUploadBytes + 1]));
        await AssertStatusAsync(HttpStatusCode.RequestEntityTooLarge, UploadAsync(client, session, new byte[MaxUploadBytes + 1], isStreamed: true));
        using var tooManyPixels = new Image<Rgba32>(3000, 2800);
        using var png = new MemoryStream();
        await tooManyPixels.SaveAsPngAsync(png, token);
        await AssertStatusAsync(HttpStatusCode.BadRequest, UploadAsync(client, session, png.ToArray()));
        Assert.Empty(await ReadHitsAsync(UploadAsync(client, session, image, isStreamed: true)));

        await AssertStatusAsync(HttpStatusCode.NoContent, owner.PostAsync("/logout"));
        await AssertStatusAsync(HttpStatusCode.Unauthorized, UploadAsync(client, session, image));
        await AssertStatusAsync(HttpStatusCode.Unauthorized, GetAsync(client, route, session, token));
    }

    /// <summary>Checks real chunked requests through the configured single-hop HTTPS proxy boundary.</summary>
    [Fact]
    public async Task TrustedProxyAcceptsStreamedImagesButKestrelRejectsOversizedBodies()
    {
        await using var database = await OwnerBootstrapTestDatabase.CreateAsync();
        await using var app = Create(database, proxy: "127.0.0.1");
        app.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
        using var owner = new Browser(app.CreateClient());
        using var client = app.CreateClient();
        (string Name, string Value)[] proxy = [("Host", "violet.test"), ("X-Forwarded-For", "198.51.100.25"), ("X-Forwarded-Proto", "https")];
        await AssertStatusAsync(HttpStatusCode.NoContent, owner.PostAsync("/login", new { password = Password }, Origin, proxy));
        var session = Assert.IsType<string>(owner[SessionCookie]);
        var image = await ReadFixtureAsync("apple.png", TestCancellation);
        Assert.Empty(await ReadHitsAsync(UploadAsync(client, session, image, isStreamed: true, headers: proxy)));
        Assert.StartsWith("HTTP/1.1 413 ", await SendOversizedChunkAsync(client.BaseAddress!, session, proxy), StringComparison.Ordinal);
        await AssertStatusAsync(HttpStatusCode.Forbidden, UploadAsync(client, session, image, headers: [
            ("Host", "wrong.test"), .. proxy.Skip(1), ("X-Forwarded-Host", "violet.test"),
        ]));
    }

    /// <summary>Captures an image under a unique URL without injecting any test vectors.</summary>
    private static async Task<Guid> SaveImageAsync(CaptureService capture, string tier, string name, byte[] bytes,
        CancellationToken token, string? sourcePageUrl = null) => (await capture.SaveImageAsync(new ImageCaptureRequest(tier,
            null, bytes, $"https://media.test/{name}", null, sourcePageUrl, null, null), token)).Id;

    /// <summary>Produces distinct encoded bytes for the same image.</summary>
    private static async Task<byte[]> RecompressAsync(byte[] bytes, int quality, CancellationToken token)
    {
        using var image = Image.Load<Rgba32>(bytes);
        using var jpeg = new MemoryStream();
        await image.SaveAsJpegAsync(jpeg, new JpegEncoder { Quality = quality }, token);
        return jpeg.ToArray();
    }

    /// <summary>Posts a raw image as a browser would, with optional transport or credential changes for negative tests.</summary>
    private static async Task<HttpResponseMessage> UploadAsync(HttpClient client, string? session, byte[] bytes, string type = "image/png",
        string? origin = Origin, string? bearer = null, string path = UploadPath, bool isStreamed = false,
        (string Name, string Value)[]? headers = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = isStreamed ? new StreamedImage(bytes) : new ByteArrayContent(bytes),
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue(type);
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
        return await client.SendAsync(request, TestCancellation);
    }

    /// <summary>Verifies and reads the ranked API payload.</summary>
    private static async Task<ImageSearchHit[]> ReadHitsAsync(Task<HttpResponseMessage> pendingResponse)
    {
        using var response = await pendingResponse;
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        return (await response.Content.ReadFromJsonAsync<ImageSearchHit[]>(TestCancellation))!;
    }

    /// <summary>Sends a chunked request over loopback TCP and reads the status line even if Kestrel aborts the upload early.</summary>
    private static async Task<string> SendOversizedChunkAsync(Uri baseAddress, string session, (string Name, string Value)[] headers)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(baseAddress.Host, baseAddress.Port, TestCancellation);
        await using var stream = tcp.GetStream();
        var requestHeaders = new StringBuilder($"POST {UploadPath} HTTP/1.1\r\nContent-Type: image/png\r\nTransfer-Encoding: chunked\r\nOrigin: {Origin}\r\nCookie: {SessionCookie}={session}\r\nConnection: close\r\n");
        foreach (var (name, value) in headers)
        {
            requestHeaders.Append(CultureInfo.InvariantCulture, $"{name}: {value}\r\n");
        }
        requestHeaders.Append(CultureInfo.InvariantCulture, $"\r\n{MaxUploadBytes + 1:x}\r\n");
        await stream.WriteAsync(Encoding.ASCII.GetBytes(requestHeaders.ToString()), TestCancellation);
        try
        {
            await stream.WriteAsync(new byte[MaxUploadBytes + 1], TestCancellation);
            await stream.WriteAsync("\r\n0\r\n\r\n"u8.ToArray(), TestCancellation);
        }
        catch (IOException)
        {
            // Kestrel writes 413 and closes the socket once the chunk exceeds MaxUploadBytes, which can reset remaining writes on Windows.
        }
        using var reader = new StreamReader(stream, Encoding.ASCII);
        return (await reader.ReadLineAsync(TestCancellation))!;
    }

    /// <summary>Supplies a request body without a Content-Length header.</summary>
    private sealed class StreamedImage(byte[] bytes) : HttpContent
    {
        /// <inheritdoc />
        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return false;
        }

        /// <inheritdoc />
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
            stream.WriteAsync(bytes.AsMemory()).AsTask();
    }
}
