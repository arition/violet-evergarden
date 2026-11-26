using Violet.Infrastructure.Persistence.Entities;

namespace Violet.Infrastructure.Search;

/// <summary>The workspace's tier and media filter, shared by image search and library browsing.</summary>
public sealed record WorkspaceFilter(StorageTier? Tier, ItemKind? Kind, bool IsFavoritesOnly)
{
    /// <summary>Matches all tiers and item kinds without restricting to favorites.</summary>
    public static WorkspaceFilter All { get; } = new(null, null, IsFavoritesOnly: false);
}
