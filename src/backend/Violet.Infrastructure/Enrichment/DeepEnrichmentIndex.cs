using Microsoft.EntityFrameworkCore;
using Violet.Infrastructure.Persistence;
using Violet.Infrastructure.Persistence.Entities;

namespace Violet.Infrastructure.Enrichment;

/// <summary>Coordinates the active deployment and background rebuilds across API replicas.</summary>
public sealed class DeepEnrichmentIndex(VioletDbContext db, DeepEnrichmentOptions options)
{
    private static readonly TimeSpan RebuildCooldown = TimeSpan.FromMinutes(1);

    /// <summary>Activates a newer deployment. A changed signature makes each older job eligible without rewriting the queue.</summary>
    public async Task ReconcileAsync(CancellationToken cancellationToken)
    {
        if (options.Revision == 0)
        {
            return;
        }
        int? dimensions = options.EmbeddingModelId is not null ? options.Dimensions : null;
        await db.Database.ExecuteSqlAsync($"""
            UPDATE deep_index_state
            SET revision = {options.Revision}, signature = {options.Signature}, model_id = {options.EmbeddingModelId}, dimensions = {dimensions},
                generation = CASE WHEN signature = {options.Signature} THEN generation ELSE generation + 1 END
            WHERE id = {DeepIndexState.SingletonId} AND revision < {options.Revision}
            """, cancellationToken);
    }

    /// <summary>Returns the version this process can claim, or null if no provider is usable for the active deployment.</summary>
    public Task<long?> GetCurrentGenerationAsync(CancellationToken cancellationToken) => options.IsEnabled
        ? ActiveDeployment().Select(state => (long?)state.Generation).SingleOrDefaultAsync(cancellationToken)
        : Task.FromResult<long?>(null);

    /// <summary>Skips query egress until this deployment has compatible stored embeddings to search.</summary>
    internal Task<long?> GetSearchGenerationAsync(CancellationToken cancellationToken) => options.EmbeddingModelId is { } modelId
        ? ActiveDeployment().Where(state => state.ModelId == modelId && state.Dimensions == options.Dimensions &&
                db.TextEmbeddings.Any(row => row.ModelId == modelId && row.Dimensions == options.Dimensions))
            .Select(state => (long?)state.Generation).SingleOrDefaultAsync(cancellationToken)
        : Task.FromResult<long?>(null);

    /// <summary>Matches the deployed revision and provider fingerprint against the database.</summary>
    private IQueryable<DeepIndexState> ActiveDeployment() => db.Set<DeepIndexState>()
        .Where(state => state.Revision == options.Revision && state.Signature == options.Signature);

    /// <summary>Schedules one rebuild per minute. Repeated requests in the window are accepted without queuing another generation.</summary>
    public async Task<bool> RequestRebuildAsync(CancellationToken cancellationToken)
    {
        if (options.EmbeddingModelId is null)
        {
            return false;
        }
        var changed = await db.Database.ExecuteSqlAsync($"""
            UPDATE deep_index_state SET generation = generation + 1, last_rebuild_at = clock_timestamp()
            WHERE id = {DeepIndexState.SingletonId} AND revision = {options.Revision} AND signature = {options.Signature}
              AND (last_rebuild_at IS NULL OR last_rebuild_at <= clock_timestamp() - {RebuildCooldown})
            """, cancellationToken);
        return changed == 1 || await GetCurrentGenerationAsync(cancellationToken) is not null;
    }

    /// <summary>Holds the deployment stable through output commit. No provider request runs under this lock.</summary>
    internal async Task<bool> LockGenerationAsync(long generation, CancellationToken cancellationToken) =>
        (await db.Database.SqlQuery<int>($"""
            SELECT id AS "Value" FROM deep_index_state
            WHERE id = {DeepIndexState.SingletonId} AND revision = {options.Revision}
              AND signature = {options.Signature} AND generation = {generation}
            FOR SHARE
            """).ToArrayAsync(cancellationToken)).Length != 0;
}
