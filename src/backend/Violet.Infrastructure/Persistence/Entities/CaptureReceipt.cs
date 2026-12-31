namespace Violet.Infrastructure.Persistence.Entities;

/// <summary>Keeps the original delivery result so a late retry cannot recreate a deleted item.</summary>
internal sealed class CaptureReceipt
{
    /// <summary>Client-generated identifier shared by every attempt to deliver this capture.</summary>
    public Guid CaptureId { get; init; }

    /// <summary>Item created or updated by the first successful attempt.</summary>
    public Guid ItemId { get; init; }

    /// <summary>Server time when this delivery was recorded, independent of the client clock.</summary>
    public DateTimeOffset IngestedAt { get; init; }

    /// <summary>Original Stream expiry, or null if the item was already in Vault when saved.</summary>
    public DateTimeOffset? ExpiresAt { get; init; }
}
