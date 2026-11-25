namespace Violet.Infrastructure.Persistence.Entities;

/// <summary>A membership that lets an item appear in more than one collection.</summary>
public sealed class CollectionItem
{
    /// <summary>Collection containing the item.</summary>
    public Guid CollectionId { get; init; }

    /// <summary>Item included in the collection.</summary>
    public Guid ItemId { get; init; }
}
