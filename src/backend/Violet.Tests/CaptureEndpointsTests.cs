using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Violet.Infrastructure.BlobStorage;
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
        await using var test = new CaptureTestHost();
        var (bytes, hash) = test.MakePng();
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

        var observation = new
        {
            captureId = Guid.NewGuid(),
            tier = "Stream",
            sha256 = hash,
            url = imageUrl,
            sourcePageUrl = checkedUrl,
            referrerUrl = referrer,
            title = "Observed image",
        };
        var first = await test.PostAsync<CaptureResponse>("image", observation);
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
        // An old retry still gets its original Stream receipt without undoing the promotion.
        Assert.Equal(first, await test.PostAsync<CaptureResponse>("image", observation));
        var job = await test.Db.EnrichmentJobs.SingleAsync(job => job.ItemId == first.Id, test.Token);
        Assert.Equal((EnrichmentPass.Deep, EnrichmentJobState.Pending), (job.Pass, job.State));
        Assert.False(await test.Db.VaultSnapshotRequests.AnyAsync(request => request.ItemId == first.Id, test.Token));

        var asset = await test.Db.Assets.SingleAsync(asset => asset.Sha256 == hash, test.Token);
        Assert.Equal(("image/png", 48, 24, (long)bytes.Length), (asset.MimeType, asset.Width, asset.Height, asset.ByteSize));
        Assert.NotNull(asset.Phash64);
        Assert.Equal(2, test.Files().Length);
        Assert.Equal(bytes, await test.ReadBlobAsync(hash));
        Assert.Equal("image/webp", TestRasters.Identify(await test.ReadBlobAsync(Assert.IsType<string>(asset.ThumbnailBlob))).MimeType);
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
        await using var test = new CaptureTestHost();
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
        var (screenshot, _) = test.MakePng();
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
        var job = await test.Db.EnrichmentJobs.SingleAsync(job => job.ItemId == vault.Id, test.Token);
        Assert.Equal((EnrichmentPass.Deep, EnrichmentJobState.Pending), (job.Pass, job.State));
        Assert.False(await test.Db.VaultSnapshotRequests.AnyAsync(request => request.ItemId == vault.Id, test.Token));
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
        await using var test = new CaptureTestHost();
        await test.SetSettingAsync("visual_snapshots_enabled", true);
        Assert.True((await test.PostAsync<PreflightResponse>("preflight", new { })).VisualSnapshotsEnabled);
        const string firstHtml = "<!doctype html><html><body>Original</body></html>";
        const string updatedHtml = "<!doctype html><html><body>Updated</body></html>";
        var url = $"{test.BaseUrl}/snapshots";
        var (firstVisual, firstHash) = test.MakePng();
        var (secondVisual, secondHash) = test.MakePng();
        await test.ExpectAsync("webpage", new { tier = "Vault", url, htmlSnapshot = firstHtml }, HttpStatusCode.Conflict);
        await test.ExpectAsync("webpage", new
        {
            tier = "Vault",
            url,
            htmlSnapshot = firstHtml,
            visualSnapshot = "not an image"u8.ToArray(),
        }, HttpStatusCode.BadRequest);
        Assert.Empty(test.Files());
        var original = new
        {
            captureId = Guid.NewGuid(),
            capturedAt = DateTime.UtcNow.Date.AddDays(-4),
            tier = "Vault",
            url,
            notes = "First draft",
            htmlSnapshot = firstHtml,
            visualSnapshot = firstVisual,
        };
        var first = await test.PostAsync<CaptureResponse>("webpage", original);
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
            notes = "Final draft",
            htmlSnapshot = updatedHtml,
            visualSnapshot = secondVisual,
        });
        Assert.Equal(first.Id, updated.Id);
        Assert.DoesNotContain(test.Files(), filename => Path.GetFileName(filename) == firstHash);
        Assert.Equal(firstHtml, Encoding.UTF8.GetString(await test.ReadBlobAsync(Assert.IsType<string>(secondItem.HtmlSnapshotBlob), BlobEncoding.ZstandardHtml)));
        await test.SetSettingAsync("visual_snapshots_enabled", false);
        Assert.Equal(first, await test.PostAsync<CaptureResponse>("webpage", new { tier = "Vault", url }));
        // The original response was lost. A retry must neither reapply that save nor fail the new screenshot policy.
        Assert.Equal(first, await test.PostAsync<CaptureResponse>("webpage", original));
        var updatedItem = await test.ItemAsync(first.Id);
        Assert.Equal(original.capturedAt, updatedItem.CapturedAt.UtcDateTime);
        Assert.Equal("Final draft", updatedItem.Notes);
        Assert.Equal(secondHash, updatedItem.VisualSnapshotBlob);
        Assert.Equal(secondVisual, await test.ReadBlobAsync(secondHash));
        Assert.Equal(updatedHtml, Encoding.UTF8.GetString(await test.ReadBlobAsync(Assert.IsType<string>(updatedItem.HtmlSnapshotBlob), BlobEncoding.ZstandardHtml)));
    }

    /// <summary>Changing the cover retires its suggestions and files, but keeps the owner's tags.</summary>
    [Fact]
    public async Task ReplacingPrimaryImageRetiresOnlyItsUnsharedContent()
    {
        await using var test = new CaptureTestHost();
        var url = $"{test.BaseUrl}/cover";
        var (original, hash) = test.MakePng();
        var (replacement, _) = test.MakePng();
        var manual = $"{test.BaseUrl}/manual";
        var saved = await test.PostAsync<CaptureResponse>("webpage", new
        {
            tier = "Vault",
            url,
            htmlSnapshot = "<!doctype html><html><body>Cover</body></html>",
            tags = new[] { manual },
            images = new[] { new { bytes = original, role = "Primary" } },
        });
        var suggested = new Tag { Id = Guid.NewGuid(), Name = $"{test.BaseUrl}/suggestion" };
        test.Db.AddRange(suggested, new ItemTag { ItemId = saved.Id, TagId = suggested.Id, Source = TagSource.Ai });
        await test.Db.SaveChangesAsync(test.Token);

        await test.PostAsync<CaptureResponse>("webpage", new
        {
            tier = "Vault",
            url,
            images = new[] { new { bytes = replacement, role = "Primary" } },
        });
        var result = await test.PostAsync<PreflightResponse>("preflight", new { sha256Hashes = new[] { hash } });
        Assert.False(Assert.Single(result.Images).Present);
        Assert.DoesNotContain(test.Files(), file => Path.GetFileName(file) == hash);
        var tags = await (from link in test.Db.ItemTags
                          join tag in test.Db.Tags on link.TagId equals tag.Id
                          where link.ItemId == saved.Id
                          select tag.Name).ToArrayAsync(test.Token);
        Assert.Equal([manual], tags);
    }

    /// <summary>Owner tags and notes ride only on Vault saves, commit with the capture, and never remove other tags.</summary>
    [Fact]
    public async Task VaultWebpageSaveAddsManualTagsAndNotes()
    {
        await using var test = new CaptureTestHost();
        const string html = "<!doctype html><html><body>Tagged</body></html>";
        var url = $"{test.BaseUrl}/tagged";
        var reading = $"{test.BaseUrl}/reading";
        var recipes = $"{test.BaseUrl}/recipes";
        await test.ExpectAsync("webpage", new { tier = "Stream", url, tags = new[] { reading } }, HttpStatusCode.BadRequest);
        await test.ExpectAsync("webpage", new { tier = "Stream", url, notes = "Read later" }, HttpStatusCode.BadRequest);
        await test.ExpectAsync("webpage", new { tier = "Vault", url, htmlSnapshot = html, tags = new[] { reading, "  " } },
            HttpStatusCode.BadRequest);
        await test.ExpectAsync("webpage", new { tier = "Vault", url, htmlSnapshot = html, tags = new[] { new string('t', 257) } },
            HttpStatusCode.BadRequest);
        await test.ExpectAsync("webpage", new
        {
            tier = "Vault",
            url,
            htmlSnapshot = html,
            tags = Enumerable.Range(0, 33).Select(index => $"{test.BaseUrl}/{index}").ToArray(),
        }, HttpStatusCode.BadRequest);
        await test.ExpectAsync("webpage", new { tier = "Vault", url, htmlSnapshot = html, notes = new string('n', 10_001) },
            HttpStatusCode.BadRequest);
        Assert.False(await test.Db.Tags.AnyAsync(tag => tag.Name.StartsWith(test.BaseUrl), test.Token));

        var saved = await test.PostAsync<CaptureResponse>("webpage", new
        {
            tier = "Vault",
            url,
            htmlSnapshot = html,
            tags = new[] { $" {reading} ", reading },
            notes = "  First read  ",
        });
        var aiTag = new Tag { Id = Guid.NewGuid(), Name = $"{test.BaseUrl}/ai" };
        test.Db.Tags.Add(aiTag);
        test.Db.ItemTags.Add(new ItemTag { ItemId = saved.Id, TagId = aiTag.Id, Source = TagSource.Ai });
        await test.Db.SaveChangesAsync(test.Token);

        Assert.Equal(saved, await test.PostAsync<CaptureResponse>("webpage", new
        {
            tier = "Vault",
            url,
            tags = new[] { recipes, reading },
            notes = " ",
        }));
        Assert.Equal("First read", (await test.ItemAsync(saved.Id)).Notes);
        Assert.Equal(saved, await test.PostAsync<CaptureResponse>("webpage", new { tier = "Vault", url, notes = "Second read" }));
        Assert.Equal("Second read", (await test.ItemAsync(saved.Id)).Notes);
        var assignments = await (from assignment in test.Db.ItemTags.AsNoTracking()
                                 join tag in test.Db.Tags on assignment.TagId equals tag.Id
                                 where assignment.ItemId == saved.Id
                                 orderby tag.Name, assignment.Source
                                 select new { tag.Name, assignment.Source }).ToArrayAsync(test.Token);
        Assert.Equal([(aiTag.Name, TagSource.Ai), (reading, TagSource.Manual), (recipes, TagSource.Manual)],
            assignments.Select(row => (row.Name, row.Source)));
    }

    /// <summary>Present is only a preflight hint. Invalid uploads and unusable files never gain new references.</summary>
    [Fact]
    public async Task RejectsUnvalidatedUploadsAndRechecksStoredBlobsAtCapture()
    {
        await using var test = new CaptureTestHost();
        var (bytes, hash) = test.MakePng();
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
        await using var test = new CaptureTestHost();
        var (bytes, hash) = test.MakePng();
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
}
