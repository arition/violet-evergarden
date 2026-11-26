using Microsoft.EntityFrameworkCore;
using Violet.Infrastructure.Persistence;
using Violet.Infrastructure.Persistence.Entities;

namespace Violet.Infrastructure.Curation;

/// <summary>Resolves a tag name shared by manual and AI assignments.</summary>
internal static class TagNames
{
    /// <summary>Looks up or adds a name without racing inserts from other items.</summary>
    internal static async Task<Guid> GetOrAddAsync(VioletDbContext db, string name, CancellationToken cancellationToken)
    {
        await db.Database.ExecuteSqlAsync($"INSERT INTO tags (id, name) VALUES ({Guid.NewGuid()}, {name}) ON CONFLICT (name) DO NOTHING",
            cancellationToken);
        return await db.Tags.Where(tag => tag.Name == name).Select(tag => tag.Id).SingleAsync(cancellationToken);
    }

    /// <summary>Adds a manual assignment of the tag to the item unless the owner already has one. The caller holds the item lock.</summary>
    internal static async Task EnsureManualAssignmentAsync(VioletDbContext db, Guid itemId, Guid tagId, CancellationToken cancellationToken)
    {
        if (!await db.ItemTags.AnyAsync(row => row.ItemId == itemId && row.TagId == tagId && row.Source == TagSource.Manual,
            cancellationToken))
        {
            db.ItemTags.Add(new ItemTag { ItemId = itemId, TagId = tagId, Source = TagSource.Manual });
        }
    }
}
