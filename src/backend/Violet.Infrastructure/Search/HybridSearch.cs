using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.ML.OnnxRuntime;
using Npgsql;
using Violet.Infrastructure.Enrichment;
using Violet.Infrastructure.Persistence;

namespace Violet.Infrastructure.Search;

/// <summary>Fuses independent item rankings and resolves the preview and webpage context of each hit.</summary>
public sealed class HybridSearch(VioletDbContext db, LexicalSearch lexical, IServiceScopeFactory scopes,
    HybridSearchOptions options, DeepEnrichmentOptions deepEnrichment)
{
    internal const int ResultLimit = 50;
    private const int RankOffset = 60;
    private static readonly TimeSpan SemanticBudget = TimeSpan.FromMilliseconds(500);

    /// <summary>Uses FTS even when an optional semantic signal is unavailable or runs out of time.</summary>
    public async Task<HybridHit[]> FindAsync(string query, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(SemanticBudget);
        var keywords = lexical.FindCandidatesAsync(query, cancellationToken);
        var visual = FindOptionalAsync<LocalVisualSearch, VisualItemCandidate>((search, token) => search.FindItemsAsync(query, token), deadline.Token);
        var deep = options.CanSendSearchQueries(deepEnrichment)
            ? FindOptionalAsync<DeepTextSearch, Guid>((search, token) => search.FindAsync(query, token), deadline.Token)
            : Task.FromResult<Guid[]>([]);
        await Task.WhenAll(keywords, visual, deep);
        cancellationToken.ThrowIfCancellationRequested();

        var scores = new Dictionary<Guid, double>();
        var keywordHits = await keywords;
        var visualHits = await visual;
        AddRanks(keywordHits.Select(hit => hit.Id));
        AddRanks(visualHits.Select(hit => hit.ItemId));
        AddRanks(await deep);
        if (scores.Count == 0)
        {
            return [];
        }

        // Show the image containing the matched words before falling back to a visual neighbor.
        var bestAssets = keywordHits.Where(hit => hit.MatchedAssetId is not null)
            .ToDictionary(hit => hit.Id, hit => hit.MatchedAssetId!.Value);
        foreach (var hit in visualHits)
        {
            bestAssets.TryAdd(hit.ItemId, hit.AssetId);
        }
        var ids = scores.Keys.ToArray();
        var hits = await ReadDetailsAsync(ids, ids.Select(id => bestAssets.GetValueOrDefault(id)).ToArray(), cancellationToken);
        return [.. hits.OrderByDescending(hit => scores[hit.Id] * (hit.Tier == "Vault" ? options.VaultBoost : 1))
            .ThenBy(hit => hit.Id).Take(ResultLimit).Select(hit => new HybridHit(hit.Id, hit.Kind, hit.Tier, hit.Title,
                hit.CanonicalUrl, hit.Domain, hit.SourcePageId, hit.SourcePageUrl,
                hit.AssetId is { } assetId ? new SearchPreview(assetId, hit.Width!.Value, hit.Height!.Value, hit.HasThumbnail) : null))];

        void AddRanks(IEnumerable<Guid> rankedIds)
        {
            var rank = 0;
            foreach (var id in rankedIds)
            {
                scores[id] = scores.GetValueOrDefault(id) + 1.0 / (RankOffset + ++rank);
            }
        }
    }

    /// <summary>Gives each parallel signal its own EF context and keeps a failed signal out of fusion.</summary>
    private async Task<TResult[]> FindOptionalAsync<TSearch, TResult>(Func<TSearch, CancellationToken, Task<TResult[]>> search,
        CancellationToken cancellationToken) where TSearch : notnull
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var hits = await search(scope.ServiceProvider.GetRequiredService<TSearch>(), cancellationToken);
            return cancellationToken.IsCancellationRequested ? [] : hits;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return [];
        }
        catch (Exception exception) when (exception is NpgsqlException or OnnxRuntimeException or InvalidDataException)
        {
            return [];
        }
    }

    /// <summary>Loads live item metadata and honors the captured source URL instead of guessing from shared media.</summary>
    private Task<ResultDetails[]> ReadDetailsAsync(Guid[] itemIds, Guid[] assetIds, CancellationToken cancellationToken) =>
        db.Database.SqlQuery<ResultDetails>($"""
            SELECT i.id AS "Id", i.kind AS "Kind", i.tier AS "Tier", i.title AS "Title",
                i.canonical_url AS "CanonicalUrl", i.domain AS "Domain",
                CASE WHEN i.kind = 'Webpage' AND a.id IS NOT NULL THEN i.id ELSE page.id END AS "SourcePageId",
                CASE WHEN i.kind = 'Webpage' AND a.id IS NOT NULL THEN i.canonical_url ELSE i.source_page_url END AS "SourcePageUrl",
                a.id AS "AssetId", a.width AS "Width", a.height AS "Height", a.thumbnail_blob IS NOT NULL AS "HasThumbnail"
            FROM unnest({itemIds}, {assetIds}) AS candidates(item_id, asset_id)
            JOIN items i ON i.id = candidates.item_id
            LEFT JOIN LATERAL (
                SELECT parent.id FROM items parent WHERE parent.kind = 'Webpage' AND parent.canonical_url = i.source_page_url
                ORDER BY parent.captured_at DESC, parent.id LIMIT 1
            ) page ON true
            LEFT JOIN assets a ON a.id = CASE WHEN EXISTS (
                SELECT 1 FROM item_assets ia WHERE ia.item_id = i.id AND ia.asset_id = candidates.asset_id
            ) THEN candidates.asset_id ELSE i.primary_asset_id END
            """).ToArrayAsync(cancellationToken);

    /// <summary>One item's current display fields and nullable image metadata.</summary>
    private sealed record ResultDetails(Guid Id, string Kind, string Tier, string? Title, string? CanonicalUrl, string? Domain,
        Guid? SourcePageId, string? SourcePageUrl, Guid? AssetId, int? Width, int? Height, bool HasThumbnail);
}

/// <summary>A ranked item and its optional source page and matched image.</summary>
public sealed record HybridHit(Guid Id, string Kind, string Tier, string? Title, string? CanonicalUrl, string? Domain,
    Guid? SourcePageId, string? SourcePageUrl, SearchPreview? Preview);

/// <summary>Asset ID and original pixel dimensions for a preview; the thumbnail is a separate owner read.</summary>
public sealed record SearchPreview(Guid AssetId, int Width, int Height, bool HasThumbnail);
