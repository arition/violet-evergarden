using System.Data;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.Formats.Webp;
using SixLabors.ImageSharp.PixelFormats;
using Violet.Infrastructure.BlobStorage;
using Violet.Infrastructure.Imaging;
using Violet.Infrastructure.Persistence;
using Violet.Infrastructure.Persistence.Entities;
using Xunit;

namespace Violet.Tests;

/// <summary>Tests blob lifetime against the migrated PostgreSQL schema.</summary>
public sealed class BlobReferenceStoreTests
{
    /// <summary>Each blob column can keep a file alive on its own.</summary>
    [Theory]
    [InlineData(nameof(Asset.Sha256))]
    [InlineData(nameof(Asset.ThumbnailBlob))]
    [InlineData(nameof(Item.HtmlSnapshotBlob))]
    [InlineData(nameof(Item.VisualSnapshotBlob))]
    public async Task KeepsBlobsReferencedByAnyDatabaseRole(string role)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var db = PostgresTestDatabase.CreateContext();
        using var directory = new TestBlobDirectory();
        var blobs = directory.OpenStore();
        var references = new BlobReferenceStore(db, blobs);
        var bytes = Encoding.UTF8.GetBytes($"<!doctype html><p>{Guid.NewGuid():N}</p>");
        var digest = ComputeSha256(bytes);
        var encoding = role == nameof(Item.HtmlSnapshotBlob) ? BlobEncoding.ZstandardHtml : BlobEncoding.Raw;
        var assetId = Guid.NewGuid();
        var itemId = Guid.NewGuid();
        var otherBytes = Guid.NewGuid().ToByteArray();
        var otherDigest = ComputeSha256(otherBytes);

        try
        {
            await using (var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken))
            {
                await references.LockReferencesAsync(role == nameof(Asset.ThumbnailBlob) ? [digest, otherDigest] : [digest], cancellationToken);
                using var content = new MemoryStream(bytes);
                await blobs.WriteAsync(content, encoding, digest, cancellationToken);

                if (role is nameof(Asset.Sha256) or nameof(Asset.ThumbnailBlob))
                {
                    if (role == nameof(Asset.ThumbnailBlob))
                    {
                        using var other = new MemoryStream(otherBytes);
                        await blobs.WriteAsync(other, expectedSha256: otherDigest, cancellationToken: cancellationToken);
                    }

                    db.Assets.Add(new Asset
                    {
                        Id = assetId,
                        Sha256 = role == nameof(Asset.Sha256) ? digest : otherDigest,
                        ThumbnailBlob = role == nameof(Asset.ThumbnailBlob) ? digest : null,
                        MimeType = "image/webp",
                        Width = 32,
                        Height = 32,
                        ByteSize = role == nameof(Asset.Sha256) ? bytes.Length : otherBytes.Length,
                    });
                }
                else
                {
                    var item = CreatePage(itemId);
                    item.HtmlSnapshotBlob = role == nameof(Item.HtmlSnapshotBlob) ? digest : null;
                    item.VisualSnapshotBlob = role == nameof(Item.VisualSnapshotBlob) ? digest : null;
                    db.Items.Add(item);
                }

                await db.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            }

            Assert.False(await references.DeleteIfUnreferencedAsync(digest, cancellationToken));
            await blobs.VerifyAsync(digest, encoding, cancellationToken);
            await DeleteRowsAsync(db, assetId, itemId, cancellationToken);
            Assert.True(await references.DeleteIfUnreferencedAsync(digest, cancellationToken));
            await Assert.ThrowsAsync<FileNotFoundException>(() => blobs.VerifyAsync(digest, encoding, cancellationToken));
            Assert.True(await references.DeleteIfUnreferencedAsync(digest, cancellationToken));
        }
        finally
        {
            await DeleteRowsAsync(db, assetId, itemId, cancellationToken);
        }
    }

    /// <summary>Two captures share one image and one preview; the asset row holds both files until it is removed.</summary>
    [Fact]
    public async Task DeduplicatesOriginalAndThumbnailAcrossCaptures()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var db = PostgresTestDatabase.CreateContext();
        using var directory = new TestBlobDirectory();
        var blobs = directory.OpenStore();
        var references = new BlobReferenceStore(db, blobs);
        using var original = new Image<Rgba32>(96, 48, new Rgba32(70, 110, 180));
        using var originalBytes = new MemoryStream();
        await original.SaveAsync(originalBytes, new PngEncoder(), cancellationToken);
        var digest = ComputeSha256(originalBytes.ToArray());
        originalBytes.Position = 0;
        var derivatives = await new ImageDerivativePipeline().CreateAsync(originalBytes, maxThumbnailEdge: 48, cancellationToken);
        var thumbnailDigest = ComputeSha256(derivatives.ThumbnailWebp);
        var assetId = Guid.NewGuid();
        var first = CreatePage(Guid.NewGuid());
        var second = CreatePage(Guid.NewGuid());
        first.PrimaryAssetId = assetId;

        try
        {
            await using (var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken))
            {
                await references.LockReferencesAsync([digest, thumbnailDigest], cancellationToken);
                originalBytes.Position = 0;
                await blobs.WriteAsync(originalBytes, expectedSha256: digest, cancellationToken: cancellationToken);
                using var thumbnail = new MemoryStream(derivatives.ThumbnailWebp);
                await blobs.WriteAsync(thumbnail, expectedSha256: thumbnailDigest, cancellationToken: cancellationToken);
                db.AddRange(first, new Asset
                {
                    Id = assetId,
                    Sha256 = digest,
                    ThumbnailBlob = thumbnailDigest,
                    ByteSize = originalBytes.Length,
                    MimeType = derivatives.MimeType,
                    Width = derivatives.Width,
                    Height = derivatives.Height,
                    Phash64 = derivatives.Phash64,
                });
                await db.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            }

            await using (var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken))
            {
                await references.LockReferencesAsync([digest, thumbnailDigest], cancellationToken);
                await blobs.VerifyAsync(digest, cancellationToken: cancellationToken);
                await blobs.VerifyAsync(thumbnailDigest, cancellationToken: cancellationToken);
                var reusable = await db.Assets.SingleAsync(asset => asset.Sha256 == digest, cancellationToken);
                db.AddRange(second, new ItemAsset { ItemId = second.Id, AssetId = reusable.Id, Role = AssetRole.Embedded });
                await db.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(cancellationToken);
            }

            await db.Items.Where(item => item.Id == first.Id).ExecuteDeleteAsync(cancellationToken);
            db.ChangeTracker.Clear();
            Assert.Equal(derivatives.Phash64, (await db.Assets.SingleAsync(asset => asset.Sha256 == digest, cancellationToken)).Phash64);
            Assert.False(await references.DeleteIfUnreferencedAsync(digest, cancellationToken));
            Assert.False(await references.DeleteIfUnreferencedAsync(thumbnailDigest, cancellationToken));
            Assert.Equal(2, Directory.GetFiles(directory.Path, "*", SearchOption.AllDirectories).Length);
            using var preview = new MemoryStream();
            await blobs.CopyToAsync(thumbnailDigest, preview, cancellationToken: cancellationToken);
            preview.Position = 0;
            using var restored = await Image.LoadAsync(preview, cancellationToken);
            Assert.Equal(WebpFormat.Instance, restored.Metadata.DecodedImageFormat);
            Assert.Equal((48, 24), (restored.Width, restored.Height));

            await DeleteRowsAsync(db, assetId, second.Id, cancellationToken);
            Assert.True(await references.DeleteIfUnreferencedAsync(digest, cancellationToken));
            Assert.True(await references.DeleteIfUnreferencedAsync(thumbnailDigest, cancellationToken));
            Assert.Empty(Directory.GetFiles(directory.Path, "*", SearchOption.AllDirectories));
        }
        finally
        {
            await db.Items.Where(item => item.Id == first.Id).ExecuteDeleteAsync(cancellationToken);
            await DeleteRowsAsync(db, assetId, second.Id, cancellationToken);
        }
    }

    /// <summary>Cleanup waits for a publisher and preserves the file only if the database reference commits.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CleanupWaitsForConcurrentReferenceTransaction(bool shouldCommitReference)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var writer = PostgresTestDatabase.CreateContext();
        await using var cleaner = PostgresTestDatabase.CreateContext();
        await using var observer = PostgresTestDatabase.CreateContext();
        using var directory = new TestBlobDirectory();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var blobs = directory.OpenStore();
        var writerReferences = new BlobReferenceStore(writer, blobs);
        var cleanerReferences = new BlobReferenceStore(cleaner, directory.OpenStore());
        await writer.Database.OpenConnectionAsync(cancellationToken);
        await cleaner.Database.OpenConnectionAsync(cancellationToken);
        var writerPid = ((NpgsqlConnection)writer.Database.GetDbConnection()).ProcessID;
        var cleanerPid = ((NpgsqlConnection)cleaner.Database.GetDbConnection()).ProcessID;
        var bytes = Guid.NewGuid().ToByteArray();
        var digest = ComputeSha256(bytes);
        var page = CreatePage(Guid.NewGuid());
        page.VisualSnapshotBlob = digest;
        Task<bool>? cleanup = null;

        try
        {
            await using var transaction = await writer.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
            await writerReferences.LockReferencesAsync([digest], cancellationToken);
            using var source = new MemoryStream(bytes);
            await blobs.WriteAsync(source, expectedSha256: digest, cancellationToken: cancellationToken);
            writer.Items.Add(page);
            await writer.SaveChangesAsync(cancellationToken);

            cleanup = cleanerReferences.DeleteIfUnreferencedAsync(digest, timeout.Token);
            await WaitForBlockedCleanupAsync(observer, writerPid, cleanerPid, timeout.Token);
            if (shouldCommitReference)
            {
                await transaction.CommitAsync(cancellationToken);
            }
            else
            {
                await transaction.RollbackAsync(cancellationToken);
            }

            Assert.Equal(!shouldCommitReference, await cleanup);
            if (shouldCommitReference)
            {
                await blobs.VerifyAsync(digest, cancellationToken: cancellationToken);
            }
            else
            {
                await Assert.ThrowsAsync<FileNotFoundException>(() => blobs.VerifyAsync(digest, cancellationToken: cancellationToken));
            }
        }
        finally
        {
            if (cleanup is not null)
            {
                await timeout.CancelAsync();
                await ((Task)cleanup).WaitAsync(cancellationToken)
                    .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
            }

            await writer.Items.Where(item => item.Id == page.Id).ExecuteDeleteAsync(cancellationToken);
        }
    }

    /// <summary>Rejects reference locking outside an explicit read-committed transaction.</summary>
    [Fact]
    public async Task RejectsLockingWithoutReadCommittedTransaction()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var db = PostgresTestDatabase.CreateContext();
        using var directory = new TestBlobDirectory();
        var references = new BlobReferenceStore(db, directory.OpenStore());
        var digest = ComputeSha256("payload"u8.ToArray());

        await Assert.ThrowsAsync<InvalidOperationException>(() => references.LockReferencesAsync([digest], cancellationToken));

        await using var repeatableRead = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);
        await Assert.ThrowsAsync<InvalidOperationException>(() => references.LockReferencesAsync([digest], cancellationToken));
    }

    /// <summary>Waits until PostgreSQL reports that the writer is blocking cleanup.</summary>
    private static async Task WaitForBlockedCleanupAsync(VioletDbContext observer, int writerPid, int cleanerPid, CancellationToken cancellationToken)
    {
        while (!await observer.Database.SqlQuery<bool>($"""
            SELECT {writerPid} = ANY(pg_blocking_pids({cleanerPid})) AS "Value"
            """).SingleAsync(cancellationToken))
        {
            await Task.Delay(TimeSpan.FromMilliseconds(20), cancellationToken);
        }
    }

    /// <summary>Deletes committed test rows without touching another test's data.</summary>
    private static async Task DeleteRowsAsync(VioletDbContext db, Guid assetId, Guid itemId, CancellationToken cancellationToken)
    {
        await db.Items.Where(item => item.Id == itemId).ExecuteDeleteAsync(cancellationToken);
        await db.Assets.Where(asset => asset.Id == assetId).ExecuteDeleteAsync(cancellationToken);
    }

    /// <summary>Builds a Vault page with a per-test identifier.</summary>
    private static Item CreatePage(Guid id) => new()
    {
        Id = id,
        Kind = ItemKind.Webpage,
        Tier = StorageTier.Vault,
        CapturedAt = DateTimeOffset.UtcNow,
    };

    /// <summary>Computes the expected digest independently of the storage API.</summary>
    private static string ComputeSha256(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
}
