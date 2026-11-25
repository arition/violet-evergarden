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
}

/// <summary>Identifies a matching shared asset and its cosine distance from the query.</summary>
public sealed record LocalVisualHit(Guid AssetId, double Distance);
