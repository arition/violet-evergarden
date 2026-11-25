using Microsoft.EntityFrameworkCore;
using Violet.Infrastructure.Persistence;

namespace Violet.Infrastructure.Search;

/// <summary>Ranks keyword hits from the item, tag, and shared asset GIN indexes.</summary>
public sealed class LexicalSearch(VioletDbContext db)
{
    /// <summary>Returns up to 50 item summaries; a query without an indexable term returns no hits.</summary>
    public async Task<LexicalHit[]> FindAsync(string query, CancellationToken cancellationToken) =>
        [.. (await FindCandidatesAsync(query, cancellationToken)).Select(hit =>
            new LexicalHit(hit.Id, hit.Kind, hit.Tier, hit.Title, hit.CanonicalUrl, hit.Domain))];

    /// <summary>Keeps the best asset, if any, alongside each item's lexical rank for preview selection.</summary>
    internal Task<LexicalCandidate[]> FindCandidatesAsync(string query, CancellationToken cancellationToken) =>
        db.Database.SqlQuery<LexicalCandidate>($"""
            WITH parsed AS (
                SELECT websearch_to_tsquery('simple',
                    CASE WHEN {query} ~* '^https?://[^[:space:]]+$' THEN regexp_replace({query}, {VioletDbContext.UrlWordSeparators}, ' ', 'g')
                        ELSE {query} END) AS terms
            ), searchable AS (
                SELECT terms FROM parsed WHERE querytree(terms) NOT IN ('', 'T')
            ), asset_hits AS (
                SELECT a.id, ts_rank_cd(a.search_vector, q.terms) AS rank
                FROM searchable q JOIN assets a ON a.search_vector @@ q.terms
            ), hits AS (
                SELECT i.id, ts_rank_cd(i.search_vector, q.terms) AS rank, NULL::uuid AS asset_id
                FROM searchable q JOIN items i ON i.search_vector @@ q.terms
                UNION ALL
                SELECT it.item_id, ts_rank_cd(t.search_vector, q.terms), NULL::uuid
                FROM searchable q JOIN tags t ON t.search_vector @@ q.terms
                JOIN item_tags it ON it.tag_id = t.id
                UNION ALL
                SELECT i.id, a.rank, a.id FROM asset_hits a JOIN items i ON i.primary_asset_id = a.id
                UNION ALL
                SELECT ia.item_id, a.rank, a.id FROM asset_hits a JOIN item_assets ia ON ia.asset_id = a.id
            ), ranked AS (
                SELECT DISTINCT ON (id) id, rank, asset_id FROM hits ORDER BY id, rank DESC, asset_id NULLS LAST
            )
            SELECT i.id AS "Id", i.kind AS "Kind", i.tier AS "Tier", i.title AS "Title",
                i.canonical_url AS "CanonicalUrl", i.domain AS "Domain", r.asset_id AS "MatchedAssetId"
            FROM ranked r JOIN items i ON i.id = r.id
            ORDER BY r.rank DESC, i.captured_at DESC, i.id
            LIMIT {HybridSearch.ResultLimit}
            """).ToArrayAsync(cancellationToken);
}

/// <summary>Metadata needed to identify a lexical search result without loading its body.</summary>
public sealed record LexicalHit(Guid Id, string Kind, string Tier, string? Title, string? CanonicalUrl, string? Domain);

/// <summary>A ranked lexical item with the asset that supplied its best OCR or caption match, if applicable.</summary>
internal sealed record LexicalCandidate(Guid Id, string Kind, string Tier, string? Title, string? CanonicalUrl, string? Domain, Guid? MatchedAssetId);
