using System.Security.Cryptography;
using System.Text;
using Violet.Infrastructure.BlobStorage;
using Violet.Infrastructure.Curation;
using Violet.Infrastructure.Persistence.Entities;

namespace Violet.Infrastructure.Ingestion;

/// <summary>Validates capture input before it can be used as metadata, a lock key, or a blob.</summary>
internal static class CaptureInput
{
    /// <summary>Maximum size of an image payload, including reads of a stored original.</summary>
    internal const int MaxImageBytes = 16 * 1024 * 1024;
    private const int MaxHtmlBytes = 16 * 1024 * 1024;
    private const int MaxUrlChars = 4096;
    private const int MaxPageImages = 32;
    private const int MaxPreflightEntries = 64;
    private const int MaxCaptureTags = 32;
    private const int MaxNotesChars = 10_000;
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>Checks a preflight batch before querying storage.</summary>
    internal static void ValidatePreflight(PreflightRequest request)
    {
        if (request.Sha256Hashes?.Length > MaxPreflightEntries || request.CanonicalUrls?.Length > MaxPreflightEntries)
        {
            throw new CaptureRejectedException($"Preflight accepts up to {MaxPreflightEntries} hashes and URLs each.");
        }
    }

    /// <summary>Validates an absolute HTTP(S) URL and returns its fragment-free identity.</summary>
    internal static string? CanonicalizeUrl(string? value, string field)
    {
        if (value is null)
        {
            return null;
        }

        if (value.Length > MaxUrlChars || value.Any(ch => char.IsWhiteSpace(ch) || char.IsControl(ch)) ||
            !Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") ||
            uri.Host.Length == 0 || uri.UserInfo.Length != 0)
        {
            throw new CaptureRejectedException($"{field} must be an absolute HTTP or HTTPS URL without credentials.");
        }

        return new UriBuilder(uri) { Host = uri.IdnHost, Fragment = "" }.Uri.AbsoluteUri;
    }

    /// <summary>Checks metadata lengths and excludes NUL, which PostgreSQL text does not accept.</summary>
    internal static void ValidateText(string? text, string field, int maxChars)
    {
        if (text is not null && (text.Length > maxChars || text.Contains('\0')))
        {
            throw new CaptureRejectedException($"{field} must contain at most {maxChars} characters and no NUL.");
        }
    }

    /// <summary>
    /// Normalizes the manual tags sent with a capture by the rule curation uses, dropping repeats. Every entry must be a valid
    /// name, so a capture never saves only some of the tags the owner typed.
    /// </summary>
    internal static string[] ParseManualTags(string?[]? tags)
    {
        if (tags is null)
        {
            return [];
        }
        if (tags.Length > MaxCaptureTags)
        {
            throw new CaptureRejectedException($"A capture accepts up to {MaxCaptureTags} tags.");
        }
        var names = new List<string>(tags.Length);
        foreach (var tag in tags)
        {
            names.Add(CurationNames.Normalize(tag) ?? throw new CaptureRejectedException(
                $"Each tag must be a non-blank name of at most {CurationNames.MaxChars} characters without NUL."));
        }
        return [.. names.Distinct(StringComparer.Ordinal)];
    }

    /// <summary>Trims capture notes, returning null for blank notes so they leave any saved notes unchanged.</summary>
    internal static string? NormalizeNotes(string? notes)
    {
        var trimmed = notes?.Trim();
        ValidateText(trimmed, "notes", MaxNotesChars);
        return string.IsNullOrEmpty(trimmed) ? null : trimmed;
    }

    /// <summary>Requires an explicit retention tier.</summary>
    internal static StorageTier ParseTier(string? tier) => tier switch
    {
        nameof(StorageTier.Stream) => StorageTier.Stream,
        nameof(StorageTier.Vault) => StorageTier.Vault,
        _ => throw new CaptureRejectedException("tier must be Stream or Vault."),
    };

    /// <summary>Checks roles and constructs an unambiguous set of image occurrences.</summary>
    internal static CaptureImage[] ParsePageImages(PageImageInput?[]? inputs)
    {
        if (inputs is null)
        {
            return [];
        }
        if (inputs.Length > MaxPageImages)
        {
            throw new CaptureRejectedException($"A webpage capture accepts up to {MaxPageImages} images.");
        }

        var images = new List<CaptureImage>(inputs.Length);
        foreach (var input in inputs)
        {
            var role = input?.Role switch
            {
                nameof(AssetRole.Primary) => AssetRole.Primary,
                nameof(AssetRole.Embedded) => AssetRole.Embedded,
                nameof(AssetRole.Viewport) => AssetRole.Viewport,
                _ => throw new CaptureRejectedException("Each webpage image must specify a Primary, Embedded, or Viewport role."),
            };
            images.Add(ParseImage(input.Sha256, input.Bytes, role, input.SourceUrl));
        }

        if (images.Count(image => image.Role == AssetRole.Primary) > 1 ||
            images.Select(image => (image.Sha256, image.Role)).Distinct().Count() != images.Count)
        {
            throw new CaptureRejectedException("Each image digest and role pair must be unique, with at most one Primary image.");
        }
        return [.. images];
    }

    /// <summary>Derives the digest from content and checks any client claim before planning the write.</summary>
    internal static CaptureImage ParseImage(string? sha256, byte[]? bytes, AssetRole role, string? sourceUrl)
    {
        CanonicalizeUrl(sourceUrl, "image URL");
        if (bytes is null)
        {
            return new CaptureImage(RequireSha256(sha256), null, role, sourceUrl);
        }

        ValidateImageSize(bytes);
        var computed = ComputeSha256(bytes);
        if (sha256 is not null && RequireSha256(sha256) != computed)
        {
            throw new CaptureRejectedException("The image bytes do not match the supplied SHA-256.");
        }
        return new CaptureImage(computed, bytes, role, sourceUrl);
    }

    /// <summary>Bounds the encoded size of an uploaded image before decoding.</summary>
    internal static void ValidateImageSize(byte[] bytes)
    {
        if (bytes.Length is 0 or > MaxImageBytes)
        {
            throw new CaptureRejectedException("Image uploads must be nonempty and at most 16 MiB.");
        }
    }

    /// <summary>Checks that a digest uses the exact format required by the blob store.</summary>
    internal static string RequireSha256(string? sha256)
    {
        if (sha256 is null)
        {
            throw new CaptureRejectedException("A lowercase SHA-256 digest is required for a reference without bytes.");
        }

        try
        {
            ContentAddressedBlobStore.ValidateSha256(sha256);
        }
        catch (ArgumentException)
        {
            throw new CaptureRejectedException("Expected a lowercase 64-character SHA-256 hex digest.");
        }
        return sha256;
    }

    /// <summary>Encodes an HTML document as archived UTF-8. The client is responsible for inlining resources.</summary>
    internal static byte[] EncodeHtml(string html)
    {
        var document = html.AsSpan().Trim().TrimStart('\uFEFF').TrimStart();
        var rootStart = document.IndexOf("<html", StringComparison.OrdinalIgnoreCase);
        if (html.Length > MaxHtmlBytes || html.Contains('\0') || rootStart < 0 || document.Length <= rootStart + 5 ||
            !(char.IsWhiteSpace(document[rootStart + 5]) || document[rootStart + 5] == '>') ||
            (rootStart != 0 && !document.StartsWith("<!doctype html", StringComparison.OrdinalIgnoreCase) && !document.StartsWith("<!--", StringComparison.Ordinal)) ||
            !document.EndsWith("</html>", StringComparison.OrdinalIgnoreCase))
        {
            throw new CaptureRejectedException("htmlSnapshot must be a complete single-file HTML document of at most 16 MiB.");
        }

        try
        {
            if (StrictUtf8.GetByteCount(html) <= MaxHtmlBytes)
            {
                return StrictUtf8.GetBytes(html);
            }
        }
        catch (EncoderFallbackException)
        {
            throw new CaptureRejectedException("htmlSnapshot must be valid UTF-8 text.");
        }
        throw new CaptureRejectedException("The UTF-8 HTML snapshot must be at most 16 MiB.");
    }

    /// <summary>Computes the lowercase SHA-256 used in file paths and references.</summary>
    internal static string ComputeSha256(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));
}
