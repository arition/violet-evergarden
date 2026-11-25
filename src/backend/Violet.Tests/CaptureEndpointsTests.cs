using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.Formats.Webp;
using SixLabors.ImageSharp.PixelFormats;
using Violet.Infrastructure.BlobStorage;
using Violet.Infrastructure.Persistence;
using Violet.Infrastructure.Persistence.Entities;
using Xunit;

namespace Violet.Tests;

/// <summary>Serializes the tests that commit temporary instance settings.</summary>
[CollectionDefinition("Capture settings", DisableParallelization = true)]
public sealed class CaptureSettingsCollection;

/// <summary>Exercises capture over HTTP against a migrated disposable PostgreSQL database and a private blob directory.</summary>
[Collection("Capture settings")]
public sealed class CaptureEndpointsTests
{
    /// <summary>A client can submit only a known digest while recording distinct image and page contexts.</summary>
    [Fact]
    public async Task PreflightReusesImageBytesAndLinksBothPageArrivalOrders()
    {
        await using var test = new CaptureTest();
        var (bytes, hash) = await test.MakePngAsync();
        var pageUrl = $"{test.BaseUrl}/article";
        var otherPage = $"{test.BaseUrl}/later-page";
        var imageUrl = $"{test.BaseUrl}/image.png";
        var referrer = $"{test.BaseUrl}/referrer";
        var initial = await test.PostAsync<PreflightResponse>("preflight", new
        {
            sha256Hashes = new[] { hash },
            canonicalUrls = new[] { pageUrl },
        });
        Assert.False(Assert.Single(initial.Images).Present);
        Assert.False(Assert.Single(initial.Urls).Present);
        Assert.False(initial.VisualSnapshotsEnabled);

        var webpage = await test.PostAsync<CaptureResponse>("webpage", new
        {
            tier = "Stream",
            url = pageUrl + "?tracking=example",
            canonicalUrl = pageUrl,
            readableMarkdown = "Captured article",
            images = new[] { new { sha256 = hash, bytes, role = "Embedded", sourceUrl = imageUrl } },
        });
        var checkedUrl = pageUrl.Replace("example.test", "EXAMPLE.test:443", StringComparison.Ordinal) + "#fragment";
        var preflight = await test.PostAsync<PreflightResponse>("preflight", new
        {
            sha256Hashes = new[] { hash },
            canonicalUrls = new[] { checkedUrl },
        });
        Assert.Equal(new ImagePresence(hash, true), Assert.Single(preflight.Images));
        Assert.Equal(new UrlPresence(pageUrl, true), Assert.Single(preflight.Urls));

        var first = await test.PostAsync<CaptureResponse>("image", new
        {
            tier = "Stream",
            sha256 = hash,
            url = imageUrl,
            sourcePageUrl = checkedUrl,
            referrerUrl = referrer,
            title = "Observed image",
        });
        var second = await test.PostAsync<CaptureResponse>("image", new
        {
            tier = "Stream",
            sha256 = hash,
            url = imageUrl,
            sourcePageUrl = otherPage,
        });
        var laterPage = await test.PostAsync<CaptureResponse>("webpage", new
        {
            tier = "Stream",
            url = otherPage,
            images = new[] { new { sha256 = hash, role = "Embedded", sourceUrl = imageUrl } },
        });
        var promoted = await test.PostAsync<CaptureResponse>("image", new
        {
            tier = "Vault",
            sha256 = hash,
            url = imageUrl,
            sourcePageUrl = pageUrl,
        });
        Assert.NotEqual(first.Id, second.Id);
        Assert.Equal(new CaptureResponse(first.Id, "Vault", null), promoted);

        var asset = await test.Db.Assets.SingleAsync(asset => asset.Sha256 == hash, test.Token);
        Assert.Equal(("image/png", 48, 24, (long)bytes.Length), (asset.MimeType, asset.Width, asset.Height, asset.ByteSize));
        Assert.NotNull(asset.Phash64);
        Assert.Equal(2, test.Files().Length);
        Assert.Equal(bytes, await test.ReadBlobAsync(hash));
        using var thumbnail = Image.Load(await test.ReadBlobAsync(Assert.IsType<string>(asset.ThumbnailBlob)));
        Assert.Equal(WebpFormat.Instance, thumbnail.Metadata.DecodedImageFormat);
        var item = await test.ItemAsync(first.Id);
        Assert.Equal((pageUrl, referrer, "example.test", "Observed image"), (item.SourcePageUrl, item.ReferrerUrl, item.Domain, item.Title));
        Assert.Equal(asset.Id, item.PrimaryAssetId);
        foreach (var id in new[] { first.Id, second.Id })
        {
            var link = Assert.Single(await test.LinksAsync(id));
            Assert.Equal((asset.Id, AssetRole.Primary, imageUrl), (link.AssetId, link.Role, link.SourceUrl));
        }
        var pageLinks = await test.LinksAsync(webpage.Id);
        Assert.Equal(2, pageLinks.Length);
        Assert.Contains(pageLinks, link => link.AssetId == asset.Id && link.Role == AssetRole.Embedded && link.SourceUrl == imageUrl);
        Assert.Contains(pageLinks, link => link.AssetId == asset.Id && link.Role == AssetRole.Viewport && link.SourceUrl == imageUrl);
        var laterLinks = await test.LinksAsync(laterPage.Id);
        Assert.Equal(2, laterLinks.Length);
        Assert.Contains(laterLinks, link => link.AssetId == asset.Id && link.Role == AssetRole.Embedded && link.SourceUrl == imageUrl);
        Assert.Contains(laterLinks, link => link.AssetId == asset.Id && link.Role == AssetRole.Viewport && link.SourceUrl == imageUrl);
    }

    /// <summary>Explicit resave preserves the item identity, clears TTL, and adds the default compressed archive.</summary>
    [Fact]
    public async Task PromotesStreamWebpageAndRetainsDefaultHtmlArchive()
    {
        await using var test = new CaptureTest();
        await test.SetSettingAsync("stream_ttl_days", 14);
        var url = $"{test.BaseUrl}/archive";
        const string html = "<!doctype html><html><head><title>Capture</title></head><body>Article</body></html>";
        await test.ExpectAsync("webpage", new { tier = "Stream", url, htmlSnapshot = html }, HttpStatusCode.BadRequest);
        var stream = await test.PostAsync<CaptureResponse>("webpage", new
        {
            tier = "Stream",
            url,
            readableMarkdown = "# Article",
            title = "Passive title",
        });
        var before = await test.ItemAsync(stream.Id);
        Assert.Equal(before.CapturedAt.AddDays(14), before.ExpiresAt);
        Assert.Null(before.HtmlSnapshotBlob);

        await test.ExpectAsync("webpage", new { tier = "Vault", url }, HttpStatusCode.BadRequest);
        await test.ExpectAsync("webpage", new { tier = "Vault", url, htmlSnapshot = "not HTML" }, HttpStatusCode.BadRequest);
        var (screenshot, _) = await test.MakePngAsync();
        await test.ExpectAsync("webpage", new { tier = "Vault", url, htmlSnapshot = html, visualSnapshot = screenshot }, HttpStatusCode.Conflict);
        Assert.Equal(StorageTier.Stream, (await test.ItemAsync(stream.Id)).Tier);
        Assert.Empty(test.Files());

        var vault = await test.PostAsync<CaptureResponse>("webpage", new
        {
            tier = "Vault",
            url = url + "#selection",
            htmlSnapshot = html,
            title = "Saved title",
        });
        var passive = await test.PostAsync<CaptureResponse>("webpage", new { tier = "Stream", url, title = "Ignore this title" });
        var repeat = await test.PostAsync<CaptureResponse>("webpage", new { tier = "Vault", url });
        Assert.Equal(new CaptureResponse(stream.Id, "Vault", null), vault);
        Assert.Equal(vault, passive);
        Assert.Equal(vault, repeat);
        var saved = await test.ItemAsync(stream.Id);
        Assert.Equal(before.CapturedAt, saved.CapturedAt);
        Assert.Equal((StorageTier.Vault, "Saved title", "# Article"), (saved.Tier, saved.Title, saved.ReadableMarkdown));
        Assert.Null(saved.ExpiresAt);
        Assert.Null(saved.VisualSnapshotBlob);
        var htmlHash = Assert.IsType<string>(saved.HtmlSnapshotBlob);
        Assert.Equal(ComputeSha256(Encoding.UTF8.GetBytes(html)), htmlHash);
        Assert.Equal(html, Encoding.UTF8.GetString(await test.ReadBlobAsync(htmlHash, BlobEncoding.ZstandardHtml)));
        Assert.EndsWith(".html.zst", Assert.Single(test.Files()), StringComparison.Ordinal);
    }

    /// <summary>The screenshot setting controls new archives; replacing an archive cleans only unreferenced files.</summary>
    [Fact]
    public async Task StoresVisualSnapshotsOnlyWhenEnabledAndKeepsSharedArchives()
    {
        await using var test = new CaptureTest();
        await test.SetSettingAsync("visual_snapshots_enabled", true);
        Assert.True((await test.PostAsync<PreflightResponse>("preflight", new { })).VisualSnapshotsEnabled);
        const string firstHtml = "<!doctype html><html><body>Original</body></html>";
        const string updatedHtml = "<!doctype html><html><body>Updated</body></html>";
        var url = $"{test.BaseUrl}/snapshots";
        var (firstVisual, firstHash) = await test.MakePngAsync();
        var (secondVisual, secondHash) = await test.MakePngAsync();
        await test.ExpectAsync("webpage", new { tier = "Vault", url, htmlSnapshot = firstHtml }, HttpStatusCode.Conflict);
        await test.ExpectAsync("webpage", new
        {
            tier = "Vault",
            url,
            htmlSnapshot = firstHtml,
            visualSnapshot = "not an image"u8.ToArray(),
        }, HttpStatusCode.BadRequest);
        Assert.Empty(test.Files());
        var first = await test.PostAsync<CaptureResponse>("webpage", new
        {
            tier = "Vault",
            url,
            htmlSnapshot = firstHtml,
            visualSnapshot = firstVisual,
        });
        var second = await test.PostAsync<CaptureResponse>("webpage", new
        {
            tier = "Vault",
            url = $"{test.BaseUrl}/also-saved",
            htmlSnapshot = firstHtml,
            visualSnapshot = secondVisual,
        });
        var firstItem = await test.ItemAsync(first.Id);
        var secondItem = await test.ItemAsync(second.Id);
        Assert.Equal(firstHash, firstItem.VisualSnapshotBlob);
        Assert.Equal(firstVisual, await test.ReadBlobAsync(firstHash));
        Assert.Equal(firstItem.HtmlSnapshotBlob, secondItem.HtmlSnapshotBlob);

        var updated = await test.PostAsync<CaptureResponse>("webpage", new
        {
            tier = "Vault",
            url,
            htmlSnapshot = updatedHtml,
            visualSnapshot = secondVisual,
        });
        Assert.Equal(first.Id, updated.Id);
        Assert.DoesNotContain(test.Files(), filename => Path.GetFileName(filename) == firstHash);
        Assert.Equal(firstHtml, Encoding.UTF8.GetString(await test.ReadBlobAsync(Assert.IsType<string>(secondItem.HtmlSnapshotBlob), BlobEncoding.ZstandardHtml)));
        await test.SetSettingAsync("visual_snapshots_enabled", false);
        Assert.Equal(first, await test.PostAsync<CaptureResponse>("webpage", new { tier = "Vault", url }));
        var updatedItem = await test.ItemAsync(first.Id);
        Assert.Equal(secondHash, updatedItem.VisualSnapshotBlob);
        Assert.Equal(secondVisual, await test.ReadBlobAsync(secondHash));
        Assert.Equal(updatedHtml, Encoding.UTF8.GetString(await test.ReadBlobAsync(Assert.IsType<string>(updatedItem.HtmlSnapshotBlob), BlobEncoding.ZstandardHtml)));
    }

    /// <summary>Present is only a preflight hint. Invalid uploads and unusable files never gain new references.</summary>
    [Fact]
    public async Task RejectsUnvalidatedUploadsAndRechecksStoredBlobsAtCapture()
    {
        await using var test = new CaptureTest();
        var (bytes, hash) = await test.MakePngAsync();
        var url = $"{test.BaseUrl}/invalid";
        var invalid = "not an image"u8.ToArray();
        var invalidHash = ComputeSha256(invalid);
        string[] malformedHashes = ["../escape"];
        await test.ExpectAsync("preflight", new { sha256Hashes = malformedHashes }, HttpStatusCode.BadRequest);
        await test.ExpectAsync("image", new { tier = "Stream", url, sha256 = invalidHash, bytes }, HttpStatusCode.BadRequest);
        await test.ExpectAsync("image", new { tier = "Stream", url, sha256 = invalidHash, bytes = invalid }, HttpStatusCode.BadRequest);
        await test.ExpectAsync("image", new { tier = "Stream", url, sha256 = hash }, HttpStatusCode.Conflict);
        Assert.Empty(test.Files());

        await test.PostAsync<CaptureResponse>("image", new { tier = "Stream", url, bytes });
        var preflight = await test.PostAsync<PreflightResponse>("preflight", new { sha256Hashes = new[] { hash } });
        Assert.True(Assert.Single(preflight.Images).Present);
        var original = Assert.Single(test.Files(), filename => Path.GetFileName(filename) == hash);
        await File.WriteAllBytesAsync(original, invalid, test.Token);
        var newUrl = $"{test.BaseUrl}/unavailable";
        await test.ExpectAsync("image", new { tier = "Vault", url = newUrl, sha256 = hash }, HttpStatusCode.Conflict);
        var stale = await test.PostAsync<PreflightResponse>("preflight", new { sha256Hashes = new[] { hash }, canonicalUrls = new[] { newUrl } });
        Assert.False(Assert.Single(stale.Images).Present);
        Assert.False(Assert.Single(stale.Urls).Present);
    }

    /// <summary>Concurrent uploads for the same image do not duplicate asset rows, files, or page identities.</summary>
    [Fact]
    public async Task ConcurrentCapturesConvergeOnSharedAssetAndItem()
    {
        await using var test = new CaptureTest();
        var (bytes, hash) = await test.MakePngAsync();
        var url = $"{test.BaseUrl}/race";
        var page = new { tier = "Stream", url, images = new[] { new { bytes, role = "Primary" } } };
        var results = await Task.WhenAll(test.PostAsync<CaptureResponse>("webpage", page), test.PostAsync<CaptureResponse>("webpage", page),
            test.PostAsync<CaptureResponse>("image", new { tier = "Vault", url = $"{test.BaseUrl}/racing-image", bytes }));
        Assert.Equal(results[0].Id, results[1].Id);
        Assert.NotEqual(results[0].Id, results[2].Id);
        var asset = await test.Db.Assets.SingleAsync(asset => asset.Sha256 == hash, test.Token);
        Assert.Equal(asset.Id, Assert.Single(await test.LinksAsync(results[0].Id)).AssetId);
        Assert.Equal(asset.Id, Assert.Single(await test.LinksAsync(results[2].Id)).AssetId);
        Assert.Equal(2, test.Files().Length);
    }

    /// <summary>Hashes test bytes independently of the ingestion implementation.</summary>
    private static string ComputeSha256(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    /// <summary>Capture response as seen by a client.</summary>
    private sealed record CaptureResponse(Guid Id, string Tier, DateTimeOffset? ExpiresAt);

    /// <summary>Preflight response as seen by a client.</summary>
    private sealed record PreflightResponse(ImagePresence[] Images, UrlPresence[] Urls, bool VisualSnapshotsEnabled);

    /// <summary>Reuse status for an image digest.</summary>
    private sealed record ImagePresence(string Sha256, bool Present);

    /// <summary>Capture status for a canonical URL.</summary>
    private sealed record UrlPresence(string CanonicalUrl, bool Present);

    /// <summary>Hosts the API on an ephemeral loopback port and cleans up the test's committed rows and files.</summary>
    private sealed class CaptureTest : IAsyncDisposable
    {
        private readonly TestBlobDirectory directory;
        private readonly WebApplicationFactory<Program> factory;
        private readonly HttpClient client;
        private readonly List<string> hashes = [];
        private readonly Dictionary<string, SystemSetting> settings = [];

        /// <summary>Starts an opt-in local host against the explicitly selected test database.</summary>
        internal CaptureTest()
        {
            Db = PostgresTestDatabase.CreateContext();
            directory = new TestBlobDirectory();
            factory = DevelopmentIngestionEndpointsTests.CreateFactory("Development", isEnabled: true,
                blobRoot: directory.Path, connectionString: Environment.GetEnvironmentVariable("VIOLET_TEST_POSTGRES"));
            factory.UseKestrel(0);
            client = factory.CreateClient();
        }

        /// <summary>Observes committed metadata through an independent connection.</summary>
        internal VioletDbContext Db { get; }

        /// <summary>Unique URL prefix for this test's item identities.</summary>
        internal string BaseUrl { get; } = $"https://example.test/{Guid.NewGuid():N}";

        /// <summary>Stops the test on cancellation.</summary>
        internal CancellationToken Token { get; } = TestContext.Current.CancellationToken;

        /// <summary>Posts JSON and reads the successful response.</summary>
        internal async Task<T> PostAsync<T>(string route, object request)
        {
            using var response = await client.PostAsJsonAsync($"/api/ingest/{route}", request, Token);
            Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(Token));
            return Assert.IsType<T>(await response.Content.ReadFromJsonAsync<T>(Token));
        }

        /// <summary>Posts JSON and checks the rejection status.</summary>
        internal async Task ExpectAsync(string route, object request, HttpStatusCode status)
        {
            using var response = await client.PostAsJsonAsync($"/api/ingest/{route}", request, Token);
            Assert.True(status == response.StatusCode, $"Expected {status}; received {response.StatusCode}: {await response.Content.ReadAsStringAsync(Token)}");
        }

        /// <summary>Commits a setting for the test HTTP host to read.</summary>
        internal async Task SetSettingAsync<T>(string key, T value)
        {
            if (!settings.TryGetValue(key, out var setting))
            {
                setting = new SystemSetting { Key = key, Value = JsonSerializer.SerializeToElement(value) };
                Db.SystemSettings.Add(setting);
                settings.Add(key, setting);
            }
            else
            {
                setting.Value = JsonSerializer.SerializeToElement(value);
            }
            await Db.SaveChangesAsync(Token);
        }

        /// <summary>Creates an image whose pixels and digest are private to this test.</summary>
        internal async Task<(byte[] Bytes, string Sha256)> MakePngAsync()
        {
            using var image = new Image<Rgba32>(48, 24);
            var salt = RandomNumberGenerator.GetBytes(48);
            image.ProcessPixelRows(accessor =>
            {
                for (var y = 0; y < accessor.Height; y++)
                {
                    var row = accessor.GetRowSpan(y);
                    for (var x = 0; x < row.Length; x++)
                    {
                        row[x] = new Rgba32(salt[x], (byte)(y * 10), salt[(x + y) % salt.Length]);
                    }
                }
            });
            using var stream = new MemoryStream();
            await image.SaveAsync(stream, new PngEncoder(), Token);
            var bytes = stream.ToArray();
            var hash = ComputeSha256(bytes);
            hashes.Add(hash);
            return (bytes, hash);
        }

        /// <summary>Reads item metadata fresh after an HTTP write.</summary>
        internal Task<Item> ItemAsync(Guid id) => Db.Items.AsNoTracking().SingleAsync(item => item.Id == id, Token);

        /// <summary>Checks which shared assets the capture links.</summary>
        internal Task<ItemAsset[]> LinksAsync(Guid id) => Db.ItemAssets.AsNoTracking().Where(link => link.ItemId == id).ToArrayAsync(Token);

        /// <summary>Lists the files stored by this test host.</summary>
        internal string[] Files() => Directory.GetFiles(directory.Path, "*", SearchOption.AllDirectories);

        /// <summary>Reads a stored blob through the public verification API.</summary>
        internal async Task<byte[]> ReadBlobAsync(string hash, BlobEncoding encoding = BlobEncoding.Raw)
        {
            using var content = new MemoryStream();
            await directory.OpenStore().CopyToAsync(hash, content, encoding, Token);
            return content.ToArray();
        }

        /// <inheritdoc />
        public async ValueTask DisposeAsync()
        {
            client.Dispose();
            await factory.DisposeAsync();
            await using var db = Db;
            using (directory)
            {
                await db.Items.Where(item => item.CanonicalUrl!.StartsWith(BaseUrl)).ExecuteDeleteAsync();
                await db.Assets.Where(asset => hashes.Contains(asset.Sha256)).ExecuteDeleteAsync();
                var keys = settings.Keys.ToArray();
                await db.SystemSettings.Where(setting => keys.Contains(setting.Key)).ExecuteDeleteAsync();
            }
        }
    }
}
