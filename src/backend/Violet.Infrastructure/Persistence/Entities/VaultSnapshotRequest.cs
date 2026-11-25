namespace Violet.Infrastructure.Persistence.Entities;

/// <summary>Snapshot outputs still to be fulfilled for a promoted Vault webpage.</summary>
public sealed class VaultSnapshotRequest
{
    /// <summary>The promoted webpage. Each webpage can have at most one pending request.</summary>
    public Guid ItemId { get; init; }

    /// <summary>Whether the HTML archive was missing at promotion.</summary>
    public bool RequestHtml { get; init; }

    /// <summary>Whether visual snapshots were enabled and the screenshot was missing at promotion.</summary>
    public bool RequestVisual { get; init; }
}
