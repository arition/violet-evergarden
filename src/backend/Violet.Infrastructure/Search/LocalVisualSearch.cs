using Microsoft.EntityFrameworkCore;
using Pgvector.EntityFrameworkCore;
using Violet.Infrastructure.Enrichment;
using Violet.Infrastructure.Persistence;

namespace Violet.Infrastructure.Search;

/// <summary>Finds shared image assets with the local SigLIP text encoder and pgvector's cosine index.</summary>
public sealed class LocalVisualSearch(VioletDbContext db, LocalEnrichmentModels models)
{
    private const int MaxQueryChars = 512;
    private const int MaxResults = 50;

    /// <summary>Encodes a natural-language query locally and returns the nearest indexed assets by cosine distance.</summary>
    public async Task<LocalVisualHit[]> FindAsync(string query, int limit, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(query.Length, MaxQueryChars, nameof(query));
        ArgumentOutOfRangeException.ThrowIfLessThan(limit, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(limit, MaxResults);

        var embedding = await models.EncodeQueryAsync(query, cancellationToken);
        return await db.Assets.Where(asset => asset.LocalSiglipVec != null)
            .OrderBy(asset => asset.LocalSiglipVec!.CosineDistance(embedding))
            .Select(asset => new LocalVisualHit(asset.Id, asset.LocalSiglipVec!.CosineDistance(embedding)))
            .Take(limit).ToArrayAsync(cancellationToken);
    }

    /// <summary>Ranks each item by its closest asset, keeping that asset for the result preview.</summary>
    internal async Task<VisualItemCandidate[]> FindItemsAsync(string query, CancellationToken cancellationToken)
    {
        // Inference runs synchronously in ONNX. Keep it off the lexical query path and never queue behind indexing.
        var embedding = await Task.Run(() => models.TryEncodeQuery(query, cancellationToken), cancellationToken);
        if (embedding is null)
        {
            return [];
        }
        return await db.Database.SqlQuery<VisualItemCandidate>($"""
            WITH distances AS MATERIALIZED (
                SELECT id, local_siglip_vec <=> {embedding} AS distance FROM assets WHERE local_siglip_vec IS NOT NULL
            ), matches AS (
                SELECT i.id AS item_id, d.id AS asset_id, d.distance FROM distances d JOIN items i ON i.primary_asset_id = d.id
                UNION ALL
                SELECT ia.item_id, d.id, d.distance FROM distances d JOIN item_assets ia ON ia.asset_id = d.id
            ), nearest AS (
                SELECT DISTINCT ON (item_id) item_id, asset_id, distance FROM matches
                WHERE distance < 'NaN'::double precision
                ORDER BY item_id, distance, asset_id
            )
            SELECT item_id AS "ItemId", asset_id AS "AssetId" FROM nearest
            ORDER BY distance, item_id LIMIT {HybridSearch.ResultLimit}
            """).ToArrayAsync(cancellationToken);
    }
}

/// <summary>Identifies the closest indexed asset on one item.</summary>
internal sealed record VisualItemCandidate(Guid ItemId, Guid AssetId);

/// <summary>Identifies a matching shared asset and its cosine distance from the query.</summary>
public sealed record LocalVisualHit(Guid AssetId, double Distance);
