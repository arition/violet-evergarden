namespace Violet.Infrastructure.Persistence.Entities;

/// <summary>A capture and its source context, independent of the lifetime of its media.</summary>
public sealed class Item
{
    /// <summary>Primary key for the captured item.</summary>
    public Guid Id { get; init; }

    /// <summary>Whether this capture represents a webpage or a standalone image.</summary>
    public ItemKind Kind { get; init; }

    /// <summary>Retention tier governing TTL expiration and snapshot eligibility.</summary>
    public StorageTier Tier { get; set; }

    /// <summary>Original URL captured for a webpage or remote image, when available.</summary>
    public string? Url { get; set; }

    /// <summary>Normalized URL used for preflight and capture deduplication.</summary>
    public string? CanonicalUrl { get; set; }

    /// <summary>Hostname extracted from the captured or originating URL.</summary>
    public string? Domain { get; set; }

    /// <summary>Page URL where a standalone viewport or context-menu image was observed.</summary>
    public string? SourcePageUrl { get; set; }

    /// <summary>HTTP or document referrer recorded during capture, when available.</summary>
    public string? ReferrerUrl { get; set; }

    /// <summary>Page title or owner-supplied label for the capture.</summary>
    public string? Title { get; set; }

    /// <summary>Extracted article content formatted as Markdown for reading and lexical search.</summary>
    public string? ReadableMarkdown { get; set; }

    /// <summary>Owner-authored notes attached to the item.</summary>
    public string? Notes { get; set; }

    /// <summary>Hero or standalone media asset displayed as the item's primary visual, if any.</summary>
    public Guid? PrimaryAssetId { get; set; }

    /// <summary>Identifies the image and vision model whose tag suggestions have been offered for this item.</summary>
    public string? DeepVisionInput { get; set; }

    /// <summary>Lowercase SHA-256 hex digest of the single-file HTML before compression (<c>Vault</c> webpages only).</summary>
    public string? HtmlSnapshotBlob { get; set; }

    /// <summary>Lowercase SHA-256 hex digest of the optional full-page screenshot blob (<c>Vault</c> webpages only).</summary>
    public string? VisualSnapshotBlob { get; set; }

    /// <summary>Marks the item as favorited and exempts <see cref="StorageTier.Stream" /> captures from TTL reaping.</summary>
    public bool IsFavorite { get; set; }

    /// <summary>UTC timestamp when the capture was recorded.</summary>
    public DateTimeOffset CapturedAt { get; init; }

    /// <summary>UTC expiration timestamp required for <see cref="StorageTier.Stream" /> items and <see langword="null" /> in <see cref="StorageTier.Vault" />.</summary>
    public DateTimeOffset? ExpiresAt { get; set; }
}

/// <summary>The type of content captured.</summary>
public enum ItemKind
{
    /// <summary>Captured article or web document.</summary>
    Webpage,

    /// <summary>Standalone captured or uploaded image.</summary>
    Image,
}

/// <summary>Stream captures expire; Vault captures are kept until deleted.</summary>
public enum StorageTier
{
    /// <summary>Passive capture subject to rolling TTL retention unless promoted or favorited.</summary>
    Stream,

    /// <summary>Explicitly saved or promoted capture retained permanently.</summary>
    Vault,
}
