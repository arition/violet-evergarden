using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Violet.Infrastructure.BlobStorage;
using Violet.Infrastructure.Persistence;

namespace Violet.Infrastructure.Retention;

/// <summary>Removes item metadata before cleaning up files that lost their last reference.</summary>
public sealed class ItemDeletion(VioletDbContext db, BlobReferenceStore references, ILogger<ItemDeletion> logger)
{
    /// <summary>Deletes one item, returning false if it has already been removed.</summary>
    public async Task<bool> DeleteAsync(Guid itemId, CancellationToken cancellationToken)
    {
        string[] candidateDigests;
        await using (var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken))
        {
            if (await ItemWriteLocks.FindAsync(db, itemId, cancellationToken) is null)
            {
                return false;
            }
            candidateDigests = await DeleteLockedAsync([itemId], cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        await CleanBlobsAsync(candidateDigests, cancellationToken);
        return true;
    }

    /// <summary>Removes items and their unshared assets inside the caller's transaction, after the caller locks the items.</summary>
    internal async Task<string[]> DeleteLockedAsync(Guid[] itemIds, CancellationToken cancellationToken)
    {
        var items = db.Items.Where(item => itemIds.Contains(item.Id));
        var snapshots = await items.Select(item => new { item.HtmlSnapshotBlob, item.VisualSnapshotBlob }).ToArrayAsync(cancellationToken);
        var snapshotDigests = snapshots.SelectMany(item => new[] { item.HtmlSnapshotBlob, item.VisualSnapshotBlob }).OfType<string>();
        var linkedAssetIds = db.ItemAssets.Where(link => itemIds.Contains(link.ItemId)).Select(link => link.AssetId);
        var candidateAssets = await db.Assets.Where(asset => linkedAssetIds.Contains(asset.Id) ||
                items.Any(item => item.PrimaryAssetId == asset.Id))
            .Select(asset => new { asset.Id, asset.Sha256, asset.ThumbnailBlob }).ToArrayAsync(cancellationToken);

        // Capture takes item locks first too. The digest locks serialize the last-link decision with new links.
        await references.LockReferencesAsync(
            snapshotDigests.Concat(GetAssetDigests(candidateAssets.Select(asset => (asset.Sha256, asset.ThumbnailBlob)))),
            cancellationToken);
        await items.ExecuteDeleteAsync(cancellationToken);

        var candidateAssetIds = candidateAssets.Select(asset => asset.Id).ToArray();
        var orphanedAssets = db.Assets.Where(asset => candidateAssetIds.Contains(asset.Id) &&
            !db.Items.Any(item => item.PrimaryAssetId == asset.Id) && !db.ItemAssets.Any(link => link.AssetId == asset.Id));
        var removedAssets = await orphanedAssets.Select(asset => new { asset.Sha256, asset.ThumbnailBlob }).ToArrayAsync(cancellationToken);
        await orphanedAssets.ExecuteDeleteAsync(cancellationToken);
        return [.. snapshotDigests.Concat(GetAssetDigests(removedAssets.Select(asset => (asset.Sha256, asset.ThumbnailBlob)))).Distinct()];
    }

    /// <summary>Rechecks each candidate under a fresh digest lock after the metadata transaction commits.</summary>
    internal async Task CleanBlobsAsync(string[] digests, CancellationToken cancellationToken)
    {
        foreach (var digest in digests)
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    await references.DeleteIfUnreferencedAsync(digest, cancellationToken);
                    break;
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or DbException or OperationCanceledException)
                {
                    if (attempt == 2 || cancellationToken.IsCancellationRequested)
                    {
                        logger.LogWarning(exception, "Could not clean up blob {Sha256} after the item deletion committed.", digest);
                        break;
                    }
                }
            }
        }
    }

    /// <summary>Yields an asset's original digest and optional thumbnail digest without intermediate arrays.</summary>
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
}
