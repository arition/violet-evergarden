using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Violet.Infrastructure.BlobStorage;
using Violet.Infrastructure.Persistence;

namespace Violet.Infrastructure.Retention;

/// <summary>Reaps expired, unfavorited Stream items and media that lost their last reference.</summary>
public sealed class StreamRetentionReaper(VioletDbContext db, BlobReferenceStore references, ILogger<StreamRetentionReaper> logger)
{
    /// <summary>Maximum number of items removed by one transaction.</summary>
    public const int BatchSize = 32;

    /// <summary>Deletes one batch, then rechecks each candidate digest before deleting files.</summary>
    public async Task<int> ReapBatchAsync(DateTimeOffset cutoff, CancellationToken cancellationToken)
    {
        Guid[] expiredItemIds;
        string[] candidateDigests;
        await using (var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken))
        {
            // Skip items being refreshed, promoted, or favorited instead of delaying those writes.
            expiredItemIds = await db.Database.SqlQuery<Guid>($"""
                SELECT id FROM items WHERE tier = 'Stream' AND NOT is_favorite AND expires_at <= {cutoff}
                ORDER BY expires_at, id LIMIT {BatchSize} FOR UPDATE SKIP LOCKED
                """).ToArrayAsync(cancellationToken);
            if (expiredItemIds.Length == 0)
            {
                return 0;
            }

            var expiredItems = db.Items.Where(item => expiredItemIds.Contains(item.Id));
            var linkedAssetIds = db.ItemAssets.Where(link => expiredItemIds.Contains(link.ItemId)).Select(link => link.AssetId);
            var candidateAssets = await db.Assets.Where(asset => linkedAssetIds.Contains(asset.Id) ||
                    expiredItems.Any(item => item.PrimaryAssetId == asset.Id))
                .Select(asset => new { asset.Id, asset.Sha256, asset.ThumbnailBlob }).ToArrayAsync(cancellationToken);

            // Capture takes item locks first too. The digest locks serialize the last-link decision with new links.
            await references.LockReferencesAsync(GetAssetDigests(candidateAssets.Select(asset => (asset.Sha256, asset.ThumbnailBlob))),
                cancellationToken);
            await expiredItems.ExecuteDeleteAsync(cancellationToken);

            var candidateAssetIds = candidateAssets.Select(asset => asset.Id).ToArray();
            var orphanedAssets = db.Assets.Where(asset => candidateAssetIds.Contains(asset.Id) &&
                !db.Items.Any(item => item.PrimaryAssetId == asset.Id) && !db.ItemAssets.Any(link => link.AssetId == asset.Id));
            var removedAssets = await orphanedAssets.Select(asset => new { asset.Sha256, asset.ThumbnailBlob }).ToArrayAsync(cancellationToken);
            await orphanedAssets.ExecuteDeleteAsync(cancellationToken);
            candidateDigests = [.. GetAssetDigests(removedAssets.Select(asset => (asset.Sha256, asset.ThumbnailBlob))).Distinct()];
            await transaction.CommitAsync(cancellationToken);
        }

        // A new capture may have reused a digest after the metadata commit. Check under a fresh digest lock.
        foreach (var digest in candidateDigests)
        {
            await CleanBlobAsync(digest, cancellationToken);
        }
        return expiredItemIds.Length;
    }

    /// <summary>Yields an asset's original digest and optional thumbnail digest.</summary>
    private static IEnumerable<string> GetAssetDigests(IEnumerable<(string Sha256, string? ThumbnailBlob)> assets)
    {
        foreach (var (sha256, thumbnailBlob) in assets)
        {
            yield return sha256;
            if (thumbnailBlob is not null)
            {
                yield return thumbnailBlob;
            }
        }
    }

    /// <summary>Retries routine cleanup failures once and logs the digest if cleanup cannot finish.</summary>
    private async Task CleanBlobAsync(string digest, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                await references.DeleteIfUnreferencedAsync(digest, cancellationToken);
                return;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or DbException or OperationCanceledException)
            {
                if (attempt == 2 || cancellationToken.IsCancellationRequested)
                {
                    logger.LogWarning(exception, "Could not clean up reaped blob {Sha256} after the retention transaction committed.", digest);
                    return;
                }
            }
        }
    }
}
