using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Violet.Api;

/// <summary>Separates snapshot item IDs from original media asset IDs in signed links.</summary>
internal enum SignedResourceKind
{
    /// <summary>The archived HTML of a Vault webpage.</summary>
    Snapshot,

    /// <summary>The original raster image of an asset.</summary>
    Media,
}

/// <summary>Signs short-lived resource URLs with a deployment key shared by API instances.</summary>
internal sealed class SignedResourceLinks(IConfiguration configuration, TimeProvider clock)
{
    internal const string SnapshotKindName = "snapshot";
    internal const string MediaKindName = "media";
    internal const string SnapshotPath = "/api/snapshots";
    internal const string MediaPath = "/api/media";
    internal const string RawRoute = "/{id:guid}/raw";
    private const int LifetimeSeconds = 5 * 60;
    private const int SignatureBytes = 32;
    private const int HexLength = SignatureBytes * 2;
    private static readonly SearchValues<char> LowerHex = SearchValues.Create("0123456789abcdef");
    private readonly byte[]? signingKey = ReadKey(configuration["SignedLinks:SigningKey"]);

    /// <summary>Indicates whether this deployment can issue or accept signed links.</summary>
    internal bool IsConfigured => signingKey is not null;

    /// <summary>Parses a route segment into a supported signed resource kind.</summary>
    internal static SignedResourceKind? ParseKind(string kind) => kind switch
    {
        SnapshotKindName => SignedResourceKind.Snapshot,
        MediaKindName => SignedResourceKind.Media,
        _ => null,
    };

    /// <summary>Creates an origin-relative URL. External callers resolve it against the configured HTTPS origin.</summary>
    internal string? CreateUrl(SignedResourceKind kind, Guid id)
    {
        if (signingKey is null)
        {
            return null;
        }

        var path = kind switch
        {
            SignedResourceKind.Snapshot => SnapshotPath,
            SignedResourceKind.Media => MediaPath,
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
        var expires = clock.GetUtcNow().ToUnixTimeSeconds() + LifetimeSeconds;
        var signature = Convert.ToHexStringLower(Sign(signingKey, kind, id, expires));
        return FormattableString.Invariant($"{path}/{id:D}/raw?exp={expires}&sig={signature}");
    }

    /// <summary>Checks the token for this route's kind and ID without accepting any other credential.</summary>
    internal bool IsValid(SignedResourceKind kind, Guid id, IQueryCollection query)
    {
        if (signingKey is null || query.Count != 2 || query["exp"] is not [string { Length: > 0 and <= 12 } expiry] || expiry[0] == '0' ||
            !long.TryParse(expiry, NumberStyles.None, CultureInfo.InvariantCulture, out var expires) ||
            query["sig"] is not [string { Length: HexLength } signature] || signature.AsSpan().ContainsAnyExcept(LowerHex))
        {
            return false;
        }

        var now = clock.GetUtcNow().ToUnixTimeSeconds();
        if (expires <= now || expires > now + LifetimeSeconds)
        {
            return false;
        }

        Span<byte> providedSignature = stackalloc byte[SignatureBytes];
        return Convert.FromHexString(signature, providedSignature, out _, out var written) == OperationStatus.Done &&
            written == SignatureBytes &&
            CryptographicOperations.FixedTimeEquals(Sign(signingKey, kind, id, expires), providedSignature);
    }

    /// <summary>Signs the stable kind, lowercase D-format UUID and Unix seconds as colon-separated ASCII.</summary>
    private static byte[] Sign(byte[] key, SignedResourceKind kind, Guid id, long expires)
    {
        var name = kind switch
        {
            SignedResourceKind.Snapshot => SnapshotKindName,
            SignedResourceKind.Media => MediaKindName,
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
        return HMACSHA256.HashData(key, Encoding.ASCII.GetBytes(FormattableString.Invariant($"{name}:{id:D}:{expires}")));
    }

    /// <summary>Requires 32 explicit key bytes and rejects single-byte repeated values used as placeholders.</summary>
    private static byte[]? ReadKey(string? configured)
    {
        if (configured is not { Length: HexLength } || configured.AsSpan().ContainsAnyExcept(LowerHex))
        {
            return null;
        }
        var bytes = Convert.FromHexString(configured);
        return bytes.AsSpan().ContainsAnyExcept(bytes[0]) ? bytes : null;
    }
}
