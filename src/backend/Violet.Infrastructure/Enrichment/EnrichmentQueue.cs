using Microsoft.EntityFrameworkCore;
using Violet.Infrastructure.Persistence;
using Violet.Infrastructure.Persistence.Entities;

namespace Violet.Infrastructure.Enrichment;

/// <summary>Persists queue entries and leases in PostgreSQL; in-memory dispatch is disposable.</summary>
public sealed class EnrichmentQueue(VioletDbContext db)
{
    private const int MaxAttempts = 3;
    private static readonly TimeSpan LeaseDuration = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);

    /// <summary>Queues missing passes and invalidates Deep work if its capture inputs changed.</summary>
    internal async Task EnqueueAsync(Guid? vaultItemId, Guid[] assetIds, CancellationToken cancellationToken, bool shouldRefreshDeep = false)
    {
        if (db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("Enqueue requires the capture transaction.");
        }
        if (assetIds.Length > 0)
        {
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO enrichment_jobs (id, pass, asset_id, state, attempt_count, created_at, available_at)
                SELECT gen_random_uuid(), 'Local', asset_id, 'Pending', 0, statement_timestamp(), statement_timestamp()
                FROM unnest({assetIds}::uuid[]) AS assets(asset_id)
                ON CONFLICT (asset_id) DO UPDATE
                SET state = 'Pending', attempt_count = 0, available_at = statement_timestamp(), last_error = NULL
                WHERE enrichment_jobs.state = 'Failed'
                """, cancellationToken);
        }
        if (vaultItemId is { } itemId)
        {
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO enrichment_jobs (id, pass, item_id, state, attempt_count, created_at, available_at)
                VALUES (gen_random_uuid(), 'Deep', {itemId}, 'Pending', 0, statement_timestamp(), statement_timestamp())
                ON CONFLICT (item_id) DO UPDATE
                SET state = 'Pending', attempt_count = 0, available_at = statement_timestamp(),
                    lease_id = NULL, lease_expires_at = NULL, last_error = NULL
                WHERE {shouldRefreshDeep} OR enrichment_jobs.state = 'Failed'
                """, cancellationToken);
            if (shouldRefreshDeep)
            {
                // The old vectors describe different content. Hide them even if the provider stays offline.
                await db.TextEmbeddings.Where(row => row.ItemId == itemId).ExecuteDeleteAsync(cancellationToken);
            }
        }
    }

    /// <summary>Finds a bounded batch without leasing jobs while they wait in memory.</summary>
    public async Task<Guid[]> FindReadyAsync(EnrichmentPass pass, int limit, CancellationToken cancellationToken, long? deepGeneration = null)
    {
        if (deepGeneration is { } generation)
        {
            // Find older generations through a separate index, regardless of their state or lease.
            var outdated = await db.Database.SqlQuery<Guid>($"""
                SELECT id AS "Value" FROM enrichment_jobs
                WHERE pass = 'Deep' AND deep_generation < {generation}
                ORDER BY deep_generation, id LIMIT {limit}
                """).ToArrayAsync(cancellationToken);
            if (outdated.Length != 0)
            {
                return outdated;
            }
        }
        return await db.Database.SqlQuery<Guid>($"""
            SELECT id AS "Value"
            FROM enrichment_jobs
            WHERE pass = {pass.ToString()} AND ({deepGeneration}::bigint IS NULL OR deep_generation = {deepGeneration}) AND
                ((state = 'Pending' AND available_at <= statement_timestamp()) OR
                 (state = 'Running' AND lease_expires_at <= statement_timestamp()))
            ORDER BY available_at, id LIMIT {limit}
            """).ToArrayAsync(cancellationToken);
    }

    /// <summary>Claims a ready job or replaces an abandoned lease without waiting for another worker.</summary>
    public async Task<EnrichmentClaim?> TryClaimAsync(EnrichmentPass pass, Guid jobId, CancellationToken cancellationToken, long? deepGeneration = null)
    {
        var leaseId = Guid.NewGuid();
        var claims = await db.Database.SqlQuery<EnrichmentClaim>($"""
            UPDATE enrichment_jobs AS job
            SET state = 'Running',
                attempt_count = CASE WHEN job.deep_generation < {deepGeneration}::bigint THEN 1 ELSE job.attempt_count + 1 END,
                deep_generation = coalesce({deepGeneration}::bigint, job.deep_generation),
                lease_id = {leaseId}, lease_expires_at = statement_timestamp() + {LeaseDuration}
            FROM (
                SELECT id FROM enrichment_jobs
                WHERE id = {jobId} AND pass = {pass.ToString()} AND
                    (deep_generation < {deepGeneration}::bigint OR
                     ({deepGeneration}::bigint IS NULL OR deep_generation = {deepGeneration}) AND
                     ((state = 'Pending' AND available_at <= statement_timestamp()) OR
                      (state = 'Running' AND lease_expires_at <= statement_timestamp())))
                FOR UPDATE SKIP LOCKED
            ) AS ready
            WHERE job.id = ready.id
            RETURNING job.id AS "JobId", job.lease_id AS "LeaseId", job.attempt_count AS "AttemptCount",
                coalesce(job.asset_id, job.item_id) AS "TargetId"
            """).ToArrayAsync(cancellationToken);
        return claims.SingleOrDefault();
    }

    /// <summary>Saves staged output and completion atomically, rolling back if the lease was lost.</summary>
    public async Task<bool> CompleteAsync(EnrichmentClaim claim, CancellationToken cancellationToken,
        Func<CancellationToken, Task<bool>>? persistOutput = null)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        // Write target rows first, as retention locks the target before cascading to the job.
        if (persistOutput is not null && !await persistOutput(cancellationToken))
        {
            return false;
        }
        await db.SaveChangesAsync(cancellationToken);
        var hasCompleted = await db.Database.ExecuteSqlAsync($"""
            UPDATE enrichment_jobs
            SET state = 'Completed', lease_id = NULL, lease_expires_at = NULL, last_error = NULL
            WHERE id = {claim.JobId} AND lease_id = {claim.LeaseId} AND lease_expires_at > clock_timestamp()
            """, cancellationToken) == 1;
        if (hasCompleted)
        {
            await transaction.CommitAsync(cancellationToken);
        }
        return hasCompleted;
    }

    /// <summary>Retries a failed attempt with a delay, or stops after the attempt budget is spent.</summary>
    public Task<int> RecordFailureAsync(EnrichmentClaim claim, CancellationToken cancellationToken)
    {
        var state = claim.AttemptCount < MaxAttempts ? "Pending" : "Failed";
        return db.Database.ExecuteSqlAsync($"""
            UPDATE enrichment_jobs
            SET state = {state}, lease_id = NULL, lease_expires_at = NULL,
                last_error = 'Enrichment attempt failed.', available_at = statement_timestamp() + {RetryDelay}
            WHERE id = {claim.JobId} AND lease_id = {claim.LeaseId} AND lease_expires_at > clock_timestamp()
            """, cancellationToken);
    }
}

/// <summary>Identifies one leased attempt; a replacement attempt receives a different lease ID.</summary>
public sealed record EnrichmentClaim(Guid JobId, Guid LeaseId, int AttemptCount, Guid TargetId);

/// <summary>Stages output in the scoped VioletDbContext and optionally persists fenced writes during completion.</summary>
public interface IEnrichmentPassHandler
{
    /// <summary>Checks pass-wide prerequisites once before the worker starts claiming jobs.</summary>
    bool IsReady() => true;

    /// <summary>Reconciles pass-wide deployment state once before polling jobs.</summary>
    Task ReconcileAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Returns the generation required to claim a job, or null for generation-free passes.</summary>
    Task<long?> GetClaimGenerationAsync(CancellationToken cancellationToken) => Task.FromResult<long?>(null);

    /// <summary>Checks whether the resolved generation allows claiming a job.</summary>
    bool CanClaim(long? generation) => true;

    /// <summary>Processes an asset (Local) or item (Deep). Honor cancellation and expect another attempt after a crash.</summary>
    Task StageOutputAsync(Guid targetId, CancellationToken cancellationToken);

    /// <summary>Stages output under an optional claim generation.</summary>
    Task StageOutputAsync(Guid targetId, long? generation, CancellationToken cancellationToken) => StageOutputAsync(targetId, cancellationToken);

    /// <summary>Applies fenced writes inside the queue completion transaction before saving tracked changes.</summary>
    Task<bool> PersistOutputAsync(long? generation, CancellationToken cancellationToken) => Task.FromResult(true);
}
