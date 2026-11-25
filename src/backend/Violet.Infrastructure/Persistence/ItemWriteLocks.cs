using Microsoft.EntityFrameworkCore;
using Violet.Infrastructure.Persistence.Entities;

namespace Violet.Infrastructure.Persistence;

/// <summary>Locks existing items for the caller's transaction, before taking any blob locks.</summary>
internal static class ItemWriteLocks
{
    /// <summary>Reserves the target for curation or reports that it was deleted.</summary>
    internal static async Task<Item?> FindAsync(VioletDbContext db, Guid id, CancellationToken cancellationToken) =>
        (await db.Items.FromSql($"SELECT * FROM items WHERE id = {id} FOR UPDATE").ToArrayAsync(cancellationToken)).SingleOrDefault();

    /// <summary>Locks the canonical webpage, preferring Vault if old data has duplicates.</summary>
    internal static async Task<Item?> FindWebpageAsync(VioletDbContext db, string canonicalUrl, CancellationToken cancellationToken) =>
        (await db.Items.FromSql($"""
            SELECT * FROM items WHERE kind = 'Webpage' AND canonical_url = {canonicalUrl}
            ORDER BY (tier = 'Vault') DESC, captured_at, id LIMIT 1 FOR UPDATE
            """).ToArrayAsync(cancellationToken)).SingleOrDefault();

    /// <summary>Locks a matching image before capture resolves or writes its blobs.</summary>
    internal static async Task<Item?> FindImageAsync(VioletDbContext db, string sha256, string? canonicalUrl, string? sourcePageUrl,
        CancellationToken cancellationToken) =>
        (await db.Items.FromSql($"""
            SELECT i.* FROM items i JOIN assets a ON i.primary_asset_id = a.id
            WHERE i.kind = 'Image' AND a.sha256 = {sha256}
              AND i.canonical_url IS NOT DISTINCT FROM {canonicalUrl} AND i.source_page_url IS NOT DISTINCT FROM {sourcePageUrl}
            ORDER BY (i.tier = 'Vault') DESC, i.captured_at, i.id LIMIT 1 FOR UPDATE OF i
            """).ToArrayAsync(cancellationToken)).SingleOrDefault();
}
