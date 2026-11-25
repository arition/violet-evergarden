using Microsoft.EntityFrameworkCore;
using Violet.Infrastructure.Persistence;

namespace Violet.Infrastructure.Search;

/// <summary>Ranks keyword hits from the stored item metadata and tag GIN indexes.</summary>
public sealed class LexicalSearch(VioletDbContext db)
{
    /// <summary>Returns up to 50 item summaries; a query without an indexable term returns no hits.</summary>
    public Task<LexicalHit[]> FindAsync(string query, CancellationToken cancellationToken) =>
        db.Database.SqlQuery<LexicalHit>($"""
            WITH parsed AS (
                SELECT websearch_to_tsquery('simple',
                    CASE WHEN {query} ~* '^https?://[^[:space:]]+$' THEN regexp_replace({query}, {VioletDbContext.UrlWordSeparators}, ' ', 'g')
                        ELSE {query} END) AS terms
            ), searchable AS (
                SELECT terms FROM parsed WHERE querytree(terms) NOT IN ('', 'T')
            ), hits AS (
                SELECT i.id, ts_rank_cd(i.search_vector, q.terms) AS rank
                FROM searchable q JOIN items i ON i.search_vector @@ q.terms
                UNION ALL
                SELECT it.item_id AS id, ts_rank_cd(t.search_vector, q.terms) AS rank
                FROM searchable q JOIN tags t ON t.search_vector @@ q.terms
                JOIN item_tags it ON it.tag_id = t.id
            ), ranked AS (
                SELECT id, max(rank) AS rank FROM hits GROUP BY id
            )
            SELECT i.id AS "Id", i.kind AS "Kind", i.tier AS "Tier", i.title AS "Title",
                i.canonical_url AS "CanonicalUrl", i.domain AS "Domain"
            FROM ranked r JOIN items i ON i.id = r.id
            ORDER BY r.rank DESC, i.captured_at DESC, i.id
            LIMIT 50
            """).ToArrayAsync(cancellationToken);
}

/// <summary>Metadata needed to identify a lexical search result without loading its body.</summary>
public sealed record LexicalHit(Guid Id, string Kind, string Tier, string? Title, string? CanonicalUrl, string? Domain);
