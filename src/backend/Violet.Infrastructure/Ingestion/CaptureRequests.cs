using Violet.Infrastructure.Persistence.Entities;

namespace Violet.Infrastructure.Ingestion;

/// <summary>Checks which image assets can be referenced and which URLs have already been captured.</summary>
public sealed record PreflightRequest(string?[]? Sha256Hashes, string?[]? CanonicalUrls);

/// <summary>Advisory deduplication results and the current screenshot setting.</summary>
public sealed record PreflightResult(PreflightImage[] Images, PreflightUrl[] Urls, bool VisualSnapshotsEnabled);

/// <summary>Whether a validated image asset can be referenced without sending its bytes.</summary>
public sealed record PreflightImage(string Sha256, bool Present);

/// <summary>Whether an item has been captured at this canonical URL.</summary>
public sealed record PreflightUrl(string CanonicalUrl, bool Present);

/// <summary>Client-extracted webpage content, its media, and any client-generated archives.</summary>
/// <param name="CaptureId">Stable ID for retries of one queued save.</param>
/// <param name="CapturedAt">When the browser captured the page, before any offline delay.</param>
/// <param name="Tags">Manual tags the owner typed with a Vault save. They are added to the item's manual tags; none are removed.</param>
/// <param name="Notes">Notes the owner typed with a Vault save. A non-blank value replaces the item's notes.</param>
public sealed record WebpageCaptureRequest(string? Tier, string? Url, string? CanonicalUrl, string? ReferrerUrl,
    string? Title, string? ReadableMarkdown, PageImageInput?[]? Images, string? HtmlSnapshot, byte[]? VisualSnapshot,
    string?[]? Tags = null, string? Notes = null, Guid? CaptureId = null, DateTimeOffset? CapturedAt = null);

/// <summary>One image occurrence on a webpage, with bytes required only for a new asset.</summary>
public sealed record PageImageInput(string? Sha256, byte[]? Bytes, string? Role, string? SourceUrl);

/// <summary>A standalone image, optionally with the canonical URL of the page on which it appeared.</summary>
/// <param name="CaptureId">Stable ID across retries, including a retry that sends the original bytes.</param>
/// <param name="CapturedAt">When the browser captured the image, before any offline delay.</param>
public sealed record ImageCaptureRequest(string? Tier, string? Sha256, byte[]? Bytes, string? Url,
    string? CanonicalUrl, string? SourcePageUrl, string? ReferrerUrl, string? Title,
    Guid? CaptureId = null, DateTimeOffset? CapturedAt = null);

/// <summary>The saved item identity and effective retention after the capture.</summary>
public sealed record CaptureResult(Guid Id, string Tier, DateTimeOffset? ExpiresAt);

/// <summary>A rejected capture request. A conflict can require retrying with current settings or bytes.</summary>
public sealed class CaptureRejectedException(string message, bool isConflict = false) : Exception(message)
{
    /// <summary>Whether current storage or settings prevented the request from succeeding.</summary>
    public bool IsConflict { get; } = isConflict;
}

/// <summary>Validated image bytes or a request to reuse the stored asset identified by this digest.</summary>
internal sealed record CaptureImage(string Sha256, byte[]? Bytes, AssetRole Role, string? SourceUrl);
