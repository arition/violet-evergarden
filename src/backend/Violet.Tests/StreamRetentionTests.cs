using System.Data;
using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Violet.Infrastructure.BlobStorage;
using Violet.Infrastructure.Persistence;
using Violet.Infrastructure.Persistence.Entities;
using Violet.Infrastructure.Retention;
using Xunit;

namespace Violet.Tests;

/// <summary>Checks retention against committed PostgreSQL captures and a private blob directory.</summary>
[Collection("Capture settings")]
public sealed class StreamRetentionTests
{
    /// <summary>Reaps expired Stream captures and orphaned media without disturbing active references.</summary>
    [Fact]
    public async Task RemovesOnlyExpiredUnfavoritedStreamItemsAndTheirUnreferencedBlobs()
    {
        await using var test = new CaptureTestHost();
        var (orphan, orphanHash) = await CaptureImageAsync(test, "orphan");
        var orphanAsset = await test.Db.Assets.SingleAsync(asset => asset.Sha256 == orphanHash, test.Token);
        var (shared, sharedHash) = await CaptureImageAsync(test, "shared");
        var sharedAsset = await test.Db.Assets.SingleAsync(asset => asset.Sha256 == sharedHash, test.Token);
        var vault = await test.PostAsync<CapturedItem>("webpage", new
        {
            tier = "Vault",
            url = $"{test.BaseUrl}/shared-vault",
            htmlSnapshot = "<!doctype html><html><body>Vault article</body></html>",
            images = new[] { new { sha256 = sharedHash, role = "Embedded" } },
        });
        var (active, activeHash) = await CaptureImageAsync(test, "active");
        var activeAsset = await test.Db.Assets.SingleAsync(asset => asset.Sha256 == activeHash, test.Token);
        var expiredWithActiveAsset = await test.PostAsync<CapturedItem>("image",
            new { tier = "Stream", url = $"{test.BaseUrl}/shared-active", sha256 = activeHash });
        // Exercise PrimaryAssetId on its own; the Vault case above uses only an ItemAsset link.
        await test.Db.ItemAssets.Where(link => link.ItemId == active.Id).ExecuteDeleteAsync(test.Token);

        var (screenshot, screenshotHash) = await test.MakePngAsync();
        var expiredWithScreenshot = await test.PostAsync<CapturedItem>("image",
            new { tier = "Stream", url = $"{test.BaseUrl}/screenshot-stream", bytes = screenshot });
        var screenshotAsset = await test.Db.Assets.SingleAsync(asset => asset.Sha256 == screenshotHash, test.Token);
        await test.SetSettingAsync("visual_snapshots_enabled", true);
        var screenshotVault = await test.PostAsync<CapturedItem>("webpage", new
        {
            tier = "Vault",
            url = $"{test.BaseUrl}/screenshot-vault",
            htmlSnapshot = "<!doctype html><html><body>Screenshot archive</body></html>",
            visualSnapshot = screenshot,
        });

        var (favorite, favoriteHash) = await CaptureImageAsync(test, "favorite");
        await test.VerifyAsync(HttpMethod.Put, $"/api/items/{favorite.Id}/favorite", HttpStatusCode.NoContent, new { isFavorite = true });
        using var unrelatedBytes = new MemoryStream(Guid.NewGuid().ToByteArray());
        var unrelated = await test.Blobs.WriteAsync(unrelatedBytes, cancellationToken: test.Token);
        var expired = new[] { orphan.Id, shared.Id, expiredWithActiveAsset.Id, expiredWithScreenshot.Id, favorite.Id };
        await ExpireAsync(test, expired);

        Assert.Equal(4, await ReapAsync(test));
        foreach (var id in expired.Where(id => id != favorite.Id))
        {
            await test.VerifyAsync(HttpMethod.Get, $"/api/items/{id}/curation", HttpStatusCode.NotFound);
        }
        foreach (var id in new[] { vault.Id, screenshotVault.Id, active.Id, favorite.Id })
        {
            await test.VerifyAsync(HttpMethod.Get, $"/api/items/{id}/curation", HttpStatusCode.OK);
        }
        Assert.False(await test.Db.Assets.AnyAsync(asset => asset.Id == orphanAsset.Id || asset.Id == screenshotAsset.Id, test.Token));
        foreach (var digest in new[] { orphanHash, orphanAsset.ThumbnailBlob!, screenshotAsset.ThumbnailBlob! })
        {
            await Assert.ThrowsAsync<FileNotFoundException>(() => test.ReadBlobAsync(digest));
        }
        Assert.Equal(screenshot, await test.ReadBlobAsync(screenshotHash));
        foreach (var digest in new[] { sharedHash, sharedAsset.ThumbnailBlob!, activeHash, activeAsset.ThumbnailBlob!, favoriteHash, unrelated })
        {
            await test.Blobs.VerifyAsync(digest, cancellationToken: test.Token);
        }
        Assert.Equal(sharedAsset.Id, Assert.Single(await test.LinksAsync(vault.Id)).AssetId);
        Assert.Equal(activeAsset.Id, (await test.ItemAsync(active.Id)).PrimaryAssetId);
        var archive = await test.ItemAsync(screenshotVault.Id);
        await test.Blobs.VerifyAsync(Assert.IsType<string>(archive.HtmlSnapshotBlob), BlobEncoding.ZstandardHtml, test.Token);
        Assert.Empty(await test.LinksAsync(shared.Id));

        Assert.Equal(0, await ReapAsync(test));
        await test.VerifyAsync(HttpMethod.Put, $"/api/items/{favorite.Id}/favorite", HttpStatusCode.NoContent, new { isFavorite = false });
        Assert.Equal(1, await ReapAsync(test));
        await Assert.ThrowsAsync<FileNotFoundException>(() => test.ReadBlobAsync(favoriteHash));
    }

    /// <summary>An in-flight Vault resave protects the item from reaping and schedules work once with a concurrent promotion.</summary>
    [Fact]
    public async Task ReaperSkipsInFlightVaultResaveOfExpiredItem()
    {
        await using var test = new CaptureTestHost();
        var (stream, hash) = await CaptureImageAsync(test, "upgrade");
        await ExpireAsync(test, [stream.Id]);
        await using var blocker = PostgresTestDatabase.CreateContext();
        await blocker.Database.OpenConnectionAsync(test.Token);
        var blockerPid = ((NpgsqlConnection)blocker.Database.GetDbConnection()).ProcessID;
        Task<CapturedItem> resave;
        Task promotion;
        await using (var transaction = await blocker.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, test.Token))
        {
            await new BlobReferenceStore(blocker, test.Blobs).LockReferencesAsync([hash], test.Token);
            resave = test.PostAsync<CapturedItem>("image", new { tier = "Vault", url = $"{test.BaseUrl}/upgrade", sha256 = hash });
            await WaitForBlockedSessionsAsync(test, blockerPid, 1);
            promotion = test.VerifyAsync(HttpMethod.Put, $"/api/items/{stream.Id}/promote", HttpStatusCode.NoContent);
            Assert.Equal(0, await ReapAsync(test));
            await transaction.CommitAsync(test.Token);
        }
        Assert.Equal(stream.Id, (await resave).Id);
        await promotion;
        Assert.Equal(0, await ReapAsync(test));
        var upgraded = await test.ItemAsync(stream.Id);
        Assert.Equal((StorageTier.Vault, null), (upgraded.Tier, upgraded.ExpiresAt));
        Assert.Equal(1, await test.Db.EnrichmentJobs.CountAsync(job => job.ItemId == stream.Id, test.Token));
        await test.Blobs.VerifyAsync(hash, cancellationToken: test.Token);
    }

    /// <summary>Reaping the last link cannot leave a concurrent new capture with missing files.</summary>
    [Fact]
    public async Task ConcurrentCaptureCanPublishSameBytesWhileExpiredItemIsReaped()
    {
        await using var test = new CaptureTestHost();
        var (bytes, hash) = await test.MakePngAsync();
        var expired = await test.PostAsync<CapturedItem>("image", new { tier = "Stream", url = $"{test.BaseUrl}/old", bytes });
        var thumbnail = await test.Db.Assets.Where(asset => asset.Sha256 == hash).Select(asset => asset.ThumbnailBlob).SingleAsync(test.Token);
        await ExpireAsync(test, [expired.Id]);
        await using var blocker = PostgresTestDatabase.CreateContext();
        await blocker.Database.OpenConnectionAsync(test.Token);
        var blockerPid = ((NpgsqlConnection)blocker.Database.GetDbConnection()).ProcessID;
        Task<int> sweep;
        Task<CapturedItem> capture;
        await using (var transaction = await blocker.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, test.Token))
        {
            await new BlobReferenceStore(blocker, test.Blobs).LockReferencesAsync([hash, Assert.IsType<string>(thumbnail)], test.Token);
            sweep = ReapAsync(test);
            await WaitForBlockedSessionsAsync(test, blockerPid, 1);
            capture = test.PostAsync<CapturedItem>("image", new { tier = "Vault", url = $"{test.BaseUrl}/new", bytes });
            await WaitForBlockedSessionsAsync(test, blockerPid, 2);
            await transaction.CommitAsync(test.Token);
        }
        Assert.Equal(1, await sweep);
        var saved = await test.ItemAsync((await capture).Id);
        await test.VerifyAsync(HttpMethod.Get, $"/api/items/{expired.Id}/curation", HttpStatusCode.NotFound);
        var asset = await test.Db.Assets.SingleAsync(asset => asset.Id == saved.PrimaryAssetId, test.Token);
        Assert.Equal(StorageTier.Vault, saved.Tier);
        Assert.Equal(bytes, await test.ReadBlobAsync(hash));
        await test.Blobs.VerifyAsync(Assert.IsType<string>(asset.ThumbnailBlob), cancellationToken: test.Token);
    }

    /// <summary>A sweep caps its write transaction and leaves any backlog for the following sweep.</summary>
    [Fact]
    public async Task LeavesExcessExpiredItemsForTheNextSweep()
    {
        await using var test = new CaptureTestHost();
        var now = DateTimeOffset.UtcNow;
        var items = Enumerable.Range(0, StreamRetentionReaper.BatchSize + 3).Select(index => new Item
        {
            Id = Guid.NewGuid(),
            CanonicalUrl = $"{test.BaseUrl}/backlog/{index}",
            Kind = ItemKind.Webpage,
            Tier = StorageTier.Stream,
            CapturedAt = now.AddDays(-2),
            ExpiresAt = now.AddDays(-1),
        });
        test.Db.Items.AddRange(items);
        await test.Db.SaveChangesAsync(test.Token);
        var backlog = test.Db.Items.Where(item => item.CanonicalUrl!.StartsWith(test.BaseUrl));
        Assert.Equal(StreamRetentionReaper.BatchSize, await ReapAsync(test));
        Assert.Equal(3, await backlog.CountAsync(test.Token));
        Assert.Equal(3, await ReapAsync(test));
        Assert.False(await backlog.AnyAsync(test.Token));
    }

    /// <summary>The configured API host reaps expired items without a request to trigger cleanup.</summary>
    [Fact]
    public async Task HostedWorkerStartsARetentionSweep()
    {
        await using var test = new CaptureTestHost();
        var (expired, hash) = await CaptureImageAsync(test, "worker");
        await ExpireAsync(test, [expired.Id]);
        await using var factory = test.CreateWorkerHost();
        using var client = factory.CreateClient();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(test.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        while (test.Files().Length > 0)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(20), timeout.Token);
        }
        Assert.False(await test.Db.Items.AnyAsync(item => item.Id == expired.Id, test.Token));
        Assert.False(await test.Db.Assets.AnyAsync(asset => asset.Sha256 == hash, test.Token));
    }

    /// <summary>A post-commit file cleanup failure retries once and logs the residual orphan digest without rolling back metadata.</summary>
    [Fact]
    public async Task LogsWarningWhenPostCommitBlobCleanupFails()
    {
        await using var test = new CaptureTestHost();
        var (expired, hash) = await CaptureImageAsync(test, "cleanup-failure");
        await ExpireAsync(test, [expired.Id]);
        var originalPath = Assert.Single(test.Files(), filename => Path.GetFileName(filename) == hash);
        File.Delete(originalPath);
        Directory.CreateDirectory(originalPath);
        var logger = new RecordingLogger<ItemDeletion>();

        try
        {
            await using var db = PostgresTestDatabase.CreateContext();
            var reaped = await new StreamRetentionReaper(db, new ItemDeletion(db, new BlobReferenceStore(db, test.Blobs), logger))
                .ReapBatchAsync(DateTimeOffset.UtcNow, test.Token);
            Assert.Equal(1, reaped);
        }
        finally
        {
            Directory.Delete(originalPath);
        }

        Assert.False(await test.Db.Items.AnyAsync(item => item.Id == expired.Id, test.Token));
        Assert.False(await test.Db.Assets.AnyAsync(asset => asset.Sha256 == hash, test.Token));
        var warning = Assert.Single(logger.Messages);
        Assert.Equal(LogLevel.Warning, warning.Level);
        Assert.Contains(hash, warning.Message, StringComparison.Ordinal);
        Assert.Empty(test.Files());
    }

    /// <summary>An in-flight capture cannot lose shared files when explicit deletion removes the other item.</summary>
    [Fact]
    public async Task ConcurrentCapturePreservesSharedBlobsDuringExplicitItemDeletion()
    {
        await using var test = new CaptureTestHost();
        var (bytes, hash) = await test.MakePngAsync();
        var existing = await test.PostAsync<CapturedItem>("image", new { tier = "Vault", url = $"{test.BaseUrl}/to-delete", bytes });
        var thumbnail = await test.Db.Assets.Where(asset => asset.Sha256 == hash).Select(asset => asset.ThumbnailBlob).SingleAsync(test.Token);
        await using var blocker = PostgresTestDatabase.CreateContext();
        await blocker.Database.OpenConnectionAsync(test.Token);
        var blockerPid = ((NpgsqlConnection)blocker.Database.GetDbConnection()).ProcessID;
        Task<bool> deletion;
        Task<CapturedItem> capture;
        await using (var transaction = await blocker.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, test.Token))
        {
            await new BlobReferenceStore(blocker, test.Blobs).LockReferencesAsync([hash, Assert.IsType<string>(thumbnail)], test.Token);
            deletion = DeleteItemAsync(test, existing.Id);
            await WaitForBlockedSessionsAsync(test, blockerPid, 1);
            capture = test.PostAsync<CapturedItem>("image", new { tier = "Vault", url = $"{test.BaseUrl}/concurrent-save", bytes });
            await WaitForBlockedSessionsAsync(test, blockerPid, 2);
            await transaction.CommitAsync(test.Token);
        }
        Assert.True(await deletion);
        var saved = await test.ItemAsync((await capture).Id);
        await test.VerifyAsync(HttpMethod.Get, $"/api/items/{existing.Id}/curation", HttpStatusCode.NotFound);
        var asset = await test.Db.Assets.SingleAsync(asset => asset.Id == saved.PrimaryAssetId, test.Token);
        Assert.Equal(bytes, await test.ReadBlobAsync(hash));
        await test.Blobs.VerifyAsync(Assert.IsType<string>(asset.ThumbnailBlob), cancellationToken: test.Token);
    }

    /// <summary>Runs one explicit item deletion on an independent connection.</summary>
    private static async Task<bool> DeleteItemAsync(CaptureTestHost test, Guid itemId)
    {
        await using var db = PostgresTestDatabase.CreateContext();
        return await new ItemDeletion(db, new BlobReferenceStore(db, test.Blobs), NullLogger<ItemDeletion>.Instance)
            .DeleteAsync(itemId, test.Token);
    }

    /// <summary>Backdates committed captures so ordinary retention can run without waiting for the TTL.</summary>
    private static Task<int> ExpireAsync(CaptureTestHost test, Guid[] ids)
    {
        var now = DateTimeOffset.UtcNow;
        return test.Db.Items.Where(item => ids.Contains(item.Id)).ExecuteUpdateAsync(update => update
            .SetProperty(item => item.CapturedAt, now.AddDays(-2)).SetProperty(item => item.ExpiresAt, now.AddDays(-1)), test.Token);
    }

    /// <summary>Runs one sweep on an independent connection.</summary>
    private static async Task<int> ReapAsync(CaptureTestHost test)
    {
        await using var db = PostgresTestDatabase.CreateContext();
        return await new StreamRetentionReaper(db, new ItemDeletion(db, new BlobReferenceStore(db, test.Blobs), NullLogger<ItemDeletion>.Instance))
            .ReapBatchAsync(DateTimeOffset.UtcNow, test.Token);
    }

    /// <summary>Waits until competing sessions reach a lock held by the test transaction.</summary>
    private static async Task WaitForBlockedSessionsAsync(CaptureTestHost test, int blockerPid, int count)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(test.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        while (await test.Db.Database.SqlQuery<int>($"""
            SELECT count(*)::int AS "Value" FROM pg_stat_activity WHERE {blockerPid} = ANY(pg_blocking_pids(pid))
            """).SingleAsync(timeout.Token) < count)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(20), timeout.Token);
        }
    }

    /// <summary>Creates a Stream image with its own digest and capture identity.</summary>
    private static async Task<(CapturedItem Item, string Hash)> CaptureImageAsync(CaptureTestHost test, string name)
    {
        var (bytes, hash) = await test.MakePngAsync();
        return (await test.PostAsync<CapturedItem>("image", new { tier = "Stream", url = $"{test.BaseUrl}/{name}", bytes }), hash);
    }

    /// <summary>The item identity returned by capture over HTTP.</summary>
    private sealed record CapturedItem(Guid Id);

    /// <summary>Records formatted log entries emitted during a test sweep.</summary>
    private sealed class RecordingLogger<T> : ILogger<T>
    {
        /// <summary>Logged levels and formatted messages in emission order.</summary>
        public List<(LogLevel Level, string Message)> Messages { get; } = [];

        /// <inheritdoc />
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        /// <inheritdoc />
        public bool IsEnabled(LogLevel logLevel) => true;

        /// <inheritdoc />
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Messages.Add((logLevel, formatter(state, exception)));
    }
}
