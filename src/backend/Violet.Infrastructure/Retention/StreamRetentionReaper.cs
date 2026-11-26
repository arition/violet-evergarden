using System.Data;
using Microsoft.EntityFrameworkCore;
using Violet.Infrastructure.Persistence;

namespace Violet.Infrastructure.Retention;

/// <summary>Reaps expired, unfavorited Stream items and media that lost their last reference.</summary>
public sealed class StreamRetentionReaper(VioletDbContext db, ItemDeletion deletion)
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

            candidateDigests = await deletion.DeleteLockedAsync(expiredItemIds, cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        await deletion.CleanBlobsAsync(candidateDigests, cancellationToken);
        return expiredItemIds.Length;
    }
}
