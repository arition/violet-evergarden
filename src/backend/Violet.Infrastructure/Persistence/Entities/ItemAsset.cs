namespace Violet.Infrastructure.Persistence.Entities;

/// <summary>Records how and where a shared asset appeared in a capture.</summary>
public sealed class ItemAsset
{
    /// <summary>Capture referencing the asset.</summary>
    public Guid ItemId { get; init; }

    /// <summary>Deduplicated media asset linked to the capture.</summary>
    public Guid AssetId { get; init; }

    /// <summary>Role the asset played within this capture.</summary>
    public AssetRole Role { get; init; }

    /// <summary>Asset URL observed inside the captured page, when applicable.</summary>
    public string? SourceUrl { get; set; }
}

/// <summary>The part an asset played in a webpage or image capture.</summary>
public enum AssetRole
{
    /// <summary>Main image for a standalone image item or lead image of a webpage (at most one per item).</summary>
    Primary,

    /// <summary>Image extracted from a webpage's article body.</summary>
    Embedded,

    /// <summary>Image observed in the browser viewport during passive browsing.</summary>
    Viewport,
}
