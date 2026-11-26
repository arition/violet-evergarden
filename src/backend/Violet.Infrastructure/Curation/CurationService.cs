using System.Data;
using Microsoft.EntityFrameworkCore;
using Violet.Infrastructure.Enrichment;
using Violet.Infrastructure.Ingestion;
using Violet.Infrastructure.Persistence;
using Violet.Infrastructure.Persistence.Entities;

namespace Violet.Infrastructure.Curation;

/// <summary>Reads and modifies owner curation without changing capture media references.</summary>
public sealed class CurationService(VioletDbContext db, EnrichmentQueue queue, LibraryEvents events)
{
    /// <summary>Reads current retention, tag assignments, and collection memberships for one item.</summary>
    public async Task<ItemCuration?> GetItemAsync(Guid itemId, CancellationToken cancellationToken)
    {
        var item = await db.Items.Where(item => item.Id == itemId)
            .Select(item => new
            {
                item.Id,
                Tier = item.Tier == StorageTier.Vault ? "Vault" : "Stream",
                item.ExpiresAt,
                item.IsFavorite,
                CollectionIds = db.CollectionItems.Where(membership => membership.ItemId == item.Id).OrderBy(membership => membership.CollectionId)
                    .Select(membership => membership.CollectionId).ToArray(),
            }).SingleOrDefaultAsync(cancellationToken);
        return item is null ? null : new ItemCuration(item.Id, item.Tier, item.ExpiresAt, item.IsFavorite,
            await ReadTagsAsync(db, itemId, cancellationToken), item.CollectionIds);
    }

    /// <summary>Lists an item's tag assignments by name, keeping a manual and an AI assignment of the same tag as separate entries.</summary>
    public static Task<CuratedTag[]> ReadTagsAsync(VioletDbContext db, Guid itemId, CancellationToken cancellationToken) =>
        (from assignment in db.ItemTags
         where assignment.ItemId == itemId
         join tag in db.Tags on assignment.TagId equals tag.Id
         orderby tag.Name, assignment.Source
         select new CuratedTag(tag.Id, tag.Name, assignment.Source == TagSource.Ai ? "ai" : "manual")).ToArrayAsync(cancellationToken);

    /// <summary>Keeps the item permanently and records any work triggered by the tier transition.</summary>
    public async Task<bool> PromoteAsync(Guid itemId, CancellationToken cancellationToken)
    {
        var wasPromoted = false;
        var wasFound = await WithLockedItemAsync(itemId, async item =>
        {
            if (item.Tier == StorageTier.Stream)
            {
                var areVisualSnapshotsEnabled = item.Kind == ItemKind.Webpage && await VaultPromotion.AreVisualSnapshotsEnabledAsync(db, cancellationToken);
                VaultPromotion.Apply(db, item, isExisting: true, areVisualSnapshotsEnabled);
                await queue.EnqueueAsync(item.Id, [], cancellationToken);
                wasPromoted = true;
            }
            return true;
        }, cancellationToken);
        if (wasPromoted)
        {
            events.PublishPromoted(itemId);
        }
        return wasFound;
    }

    /// <summary>Sets or removes TTL protection without changing the tier or expiry.</summary>
    public Task<bool> SetFavoriteAsync(Guid itemId, bool isFavorite, CancellationToken cancellationToken) => WithLockedItemAsync(itemId, item =>
    {
        item.IsFavorite = isFavorite;
        return Task.FromResult(true);
    }, cancellationToken);

    /// <summary>Lists the owner's collections in display order.</summary>
    public Task<Collection[]> ListCollectionsAsync(CancellationToken cancellationToken) =>
        db.Collections.AsNoTracking().OrderBy(collection => collection.Name).ThenBy(collection => collection.Id).ToArrayAsync(cancellationToken);

    /// <summary>Reads a collection and the identities of its members.</summary>
    public Task<CollectionDetails?> GetCollectionAsync(Guid collectionId, CancellationToken cancellationToken) =>
        db.Collections.Where(collection => collection.Id == collectionId)
            .Select(collection => new CollectionDetails(collection.Id, collection.Name, collection.CreatedAt,
                db.CollectionItems.Where(membership => membership.CollectionId == collection.Id).OrderBy(membership => membership.ItemId)
                    .Select(membership => membership.ItemId).ToArray())).SingleOrDefaultAsync(cancellationToken);

    /// <summary>Creates an empty collection.</summary>
    public async Task<Collection> CreateCollectionAsync(string name, CancellationToken cancellationToken)
    {
        var collection = new Collection { Id = Guid.NewGuid(), Name = name, CreatedAt = DateTimeOffset.UtcNow };
        db.Collections.Add(collection);
        await db.SaveChangesAsync(cancellationToken);
        return collection;
    }

    /// <summary>Renames an existing collection.</summary>
    public async Task<bool> RenameCollectionAsync(Guid collectionId, string name, CancellationToken cancellationToken) =>
        await db.Collections.Where(collection => collection.Id == collectionId)
            .ExecuteUpdateAsync(update => update.SetProperty(collection => collection.Name, name), cancellationToken) != 0;

    /// <summary>Deletes the collection and its memberships, leaving the items in place.</summary>
    public async Task<bool> DeleteCollectionAsync(Guid collectionId, CancellationToken cancellationToken) =>
        await db.Collections.Where(collection => collection.Id == collectionId).ExecuteDeleteAsync(cancellationToken) != 0;

    /// <summary>Adds or removes a membership without changing other collections or copying the item.</summary>
    public Task<bool> SetMembershipAsync(Guid collectionId, Guid itemId, bool isMember, CancellationToken cancellationToken) => WithLockedItemAsync(itemId, async _ =>
    {
        // Hold a key-share lock so a concurrent collection deletion cannot invalidate the membership write.
        var collections = await db.Database.SqlQuery<Guid>($"""
            SELECT id FROM collections WHERE id = {collectionId} FOR KEY SHARE
            """).ToArrayAsync(cancellationToken);
        if (collections.Length == 0)
        {
            return false;
        }
        var membership = db.CollectionItems.Where(row => row.CollectionId == collectionId && row.ItemId == itemId);
        if (!isMember)
        {
            await membership.ExecuteDeleteAsync(cancellationToken);
        }
        else if (!await membership.AnyAsync(cancellationToken))
        {
            db.CollectionItems.Add(new CollectionItem { CollectionId = collectionId, ItemId = itemId });
        }
        return true;
    }, cancellationToken);

    /// <summary>Adds a manual assignment without changing any AI assignment with the same name.</summary>
    public Task<bool> AddManualTagAsync(Guid itemId, string name, CancellationToken cancellationToken) => WithLockedItemAsync(itemId, async _ =>
    {
        var tagId = await TagNames.GetOrAddAsync(db, name, cancellationToken);
        await EnsureManualTagAsync(itemId, tagId, cancellationToken);
        return true;
    }, cancellationToken);

    /// <summary>Converts an AI assignment into its manual equivalent in the same transaction.</summary>
    public Task<bool> AcceptAiTagAsync(Guid itemId, Guid tagId, CancellationToken cancellationToken) => WithLockedItemAsync(itemId, async _ =>
    {
        var hadAiTag = await db.ItemTags.Where(row => row.ItemId == itemId && row.TagId == tagId && row.Source == TagSource.Ai)
            .ExecuteDeleteAsync(cancellationToken) != 0;
        if (hadAiTag)
        {
            await EnsureManualTagAsync(itemId, tagId, cancellationToken);
            return true;
        }
        return await HasManualTagAsync(itemId, tagId, cancellationToken);
    }, cancellationToken);

    /// <summary>Removes only the assignment with the specified provenance.</summary>
    public Task<bool> RemoveTagAsync(Guid itemId, Guid tagId, TagSource source, CancellationToken cancellationToken) => WithLockedItemAsync(itemId, async _ =>
    {
        await db.ItemTags.Where(row => row.ItemId == itemId && row.TagId == tagId && row.Source == source).ExecuteDeleteAsync(cancellationToken);
        return true;
    }, cancellationToken);

    /// <summary>Commits a curation change while holding the same item lock used by capture and retention.</summary>
    private async Task<bool> WithLockedItemAsync(Guid itemId, Func<Item, Task<bool>> applyChange, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        var item = await ItemWriteLocks.FindAsync(db, itemId, cancellationToken);
        if (item is null || !await applyChange(item))
        {
            return false;
        }
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    /// <summary>Tests whether the owner has already added or accepted this tag.</summary>
    private Task<bool> HasManualTagAsync(Guid itemId, Guid tagId, CancellationToken cancellationToken) =>
        db.ItemTags.AnyAsync(row => row.ItemId == itemId && row.TagId == tagId && row.Source == TagSource.Manual, cancellationToken);

    /// <summary>Adds the manual assignment under the caller's item lock if it does not exist.</summary>
    private async Task EnsureManualTagAsync(Guid itemId, Guid tagId, CancellationToken cancellationToken)
    {
        if (!await HasManualTagAsync(itemId, tagId, cancellationToken))
        {
            db.ItemTags.Add(new ItemTag { ItemId = itemId, TagId = tagId, Source = TagSource.Manual });
        }
    }
}

/// <summary>Current retention and owner curation of one item.</summary>
public sealed record ItemCuration(Guid Id, string Tier, DateTimeOffset? ExpiresAt, bool IsFavorite, CuratedTag[] Tags, Guid[] CollectionIds);

/// <summary>A reusable tag and the provenance of its assignment to an item.</summary>
public sealed record CuratedTag(Guid Id, string Name, string Source);

/// <summary>A collection and its member item IDs.</summary>
public sealed record CollectionDetails(Guid Id, string Name, DateTimeOffset CreatedAt, Guid[] ItemIds);
