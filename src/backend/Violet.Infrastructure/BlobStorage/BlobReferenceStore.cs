using System.Buffers.Binary;
using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Violet.Infrastructure.Persistence;

namespace Violet.Infrastructure.BlobStorage;

/// <summary>Coordinates blob writers and cleanup across processes sharing the database and blob root.</summary>
public sealed class BlobReferenceStore(VioletDbContext db, ContentAddressedBlobStore blobs)
{
    /// <summary>Locks a batch of digests for the lifetime of the caller's explicit read-committed database transaction.</summary>
    /// <remarks>
    /// Writers must lock all digests the operation will attach. Under the locks, write with an expected digest
    /// or verify the existing file in the appropriate encoding, then save and commit the references.
    /// Acquire the whole batch once so concurrent transactions take locks in the same order.
    /// </remarks>
    public async Task LockReferencesAsync(IEnumerable<string> sha256Hashes, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(sha256Hashes);
        if (db.Database.CurrentTransaction?.GetDbTransaction().IsolationLevel != IsolationLevel.ReadCommitted)
        {
            throw new InvalidOperationException("Blob references require an explicit read-committed transaction.");
        }

        // A shared 64-bit prefix only serializes unrelated digests; reference queries use the full hash.
        foreach (var lockKey in sha256Hashes.Select(GetLockKey).Distinct().Order())
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({lockKey})", cancellationToken);
        }
    }

    /// <summary>Removes assets that lost their last link and returns the blobs to check after commit.</summary>
    /// <remarks>The caller must hold the original and thumbnail digest locks for every candidate.</remarks>
    internal async Task<string[]> RemoveOrphanedAssetsAsync(Guid[] candidateIds, CancellationToken cancellationToken)
    {
        if (candidateIds.Length == 0)
        {
            return [];
        }
        var orphaned = db.Assets.Where(asset => candidateIds.Contains(asset.Id) &&
            !db.Items.Any(item => item.PrimaryAssetId == asset.Id) && !db.ItemAssets.Any(link => link.AssetId == asset.Id));
        var removed = await orphaned.Select(asset => new { asset.Sha256, asset.ThumbnailBlob }).ToArrayAsync(cancellationToken);
        await orphaned.ExecuteDeleteAsync(cancellationToken);
        return [.. removed.SelectMany(asset => new[] { asset.Sha256, asset.ThumbnailBlob }).OfType<string>()];
    }

    /// <summary>Removes the files for an unreferenced digest. Returns false if any committed row still references it.</summary>
    /// <remarks>
    /// Call after committing any item and asset deletions. This method owns a separate transaction so rolling back
    /// metadata changes cannot restore a reference to a file it deleted. An asset row holds its original and thumbnail
    /// even when no item links to that asset.
    /// </remarks>
    public async Task<bool> DeleteIfUnreferencedAsync(string sha256, CancellationToken cancellationToken = default)
    {
        ContentAddressedBlobStore.ValidateSha256(sha256);
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        await LockReferencesAsync([sha256], cancellationToken);

        // Query after taking the lock so the read-committed snapshot includes any writer we waited for.
        var isReferenced = await db.Assets.Where(asset => asset.Sha256 == sha256 || asset.ThumbnailBlob == sha256).Select(_ => 1)
            .Concat(db.Items.Where(item => item.HtmlSnapshotBlob == sha256 || item.VisualSnapshotBlob == sha256).Select(_ => 1))
            .AnyAsync(cancellationToken);

        if (!isReferenced)
        {
            cancellationToken.ThrowIfCancellationRequested();
            blobs.Delete(sha256);
        }

        await transaction.CommitAsync(cancellationToken);
        return !isReferenced;
    }

    /// <summary>Maps a valid SHA-256 prefix to a PostgreSQL advisory lock key.</summary>
    private static long GetLockKey(string sha256)
    {
        ContentAddressedBlobStore.ValidateSha256(sha256);
        Span<byte> prefix = stackalloc byte[sizeof(long)];
        Convert.FromHexString(sha256.AsSpan(0, prefix.Length * 2), prefix, out _, out _);
        return BinaryPrimitives.ReadInt64BigEndian(prefix);
    }
}
