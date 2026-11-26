using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace Violet.Infrastructure.Enrichment;

/// <summary>
/// One immutable snapshot of the Deep Enrichment provider settings. Deployment settings are read once per process; owner-managed
/// settings produce a new snapshot for each stored revision.
/// </summary>
public sealed class DeepEnrichmentOptions
{
    internal const int MaxDimensions = 4096;

    /// <summary>Validates the deployment revision and provider settings without including values in errors.</summary>
    public DeepEnrichmentOptions(Func<string, string?> read)
    {
        Vision = ReadProvider(read, "Vision", "chat/completions");
        Embeddings = ReadProvider(read, "Embeddings", "embeddings");
        if (read("Revision") is { } revision)
        {
            if (!long.TryParse(revision, NumberStyles.None, CultureInfo.InvariantCulture, out var version) || version <= 0)
            {
                throw new InvalidOperationException("DeepEnrichment:Revision must be a positive integer.");
            }
            Revision = version;
        }
        else if (IsEnabled)
        {
            throw new InvalidOperationException("DeepEnrichment:Revision is required when a provider is set.");
        }

        if (Embeddings is not null)
        {
            if (!int.TryParse(read("Embeddings:Dimensions"), NumberStyles.None, CultureInfo.InvariantCulture, out var dimensions) ||
                dimensions is < 1 or > MaxDimensions)
            {
                throw new InvalidOperationException($"DeepEnrichment:Embeddings:Dimensions must be from 1 to {MaxDimensions}.");
            }
            Dimensions = dimensions;
            SendDimensions = ReadFlag(read("Embeddings:SendDimensions"));
            EmbeddingModelId = Fingerprint(Embeddings.Endpoint.AbsoluteUri, Embeddings.Model, dimensions);
        }
        else if (read("Embeddings:Dimensions") is not null || read("Embeddings:SendDimensions") is not null)
        {
            throw new InvalidOperationException("Set an embedding provider before configuring its dimensions.");
        }
        VisionModelId = Vision is null ? null : Fingerprint(Vision.Endpoint.AbsoluteUri, Vision.Model);
        Signature = Fingerprint(VisionModelId, EmbeddingModelId, SendDimensions);
    }

    /// <summary>Operator-supplied deployment revision, or zero when Deep Enrichment is disabled.</summary>
    internal long Revision { get; }

    /// <summary>Fingerprint of the configured vision and embedding provider settings without secrets.</summary>
    internal string Signature { get; }

    /// <summary>Configured vision provider endpoint and wire model, if enabled.</summary>
    internal DeepProvider? Vision { get; }

    /// <summary>Configured text embedding provider endpoint and wire model, if enabled.</summary>
    internal DeepProvider? Embeddings { get; }

    /// <summary>Fingerprint of the canonical vision endpoint and model name.</summary>
    internal string? VisionModelId { get; }

    /// <summary>Fingerprint of the canonical embedding endpoint, model name, and dimension.</summary>
    internal string? EmbeddingModelId { get; }

    /// <summary>Expected vector length when an embedding provider is enabled.</summary>
    internal int Dimensions { get; }

    /// <summary>Indicates whether embedding requests include the configured dimension field.</summary>
    internal bool SendDimensions { get; }

    /// <summary>Indicates whether at least one Deep Enrichment provider is enabled.</summary>
    internal bool IsEnabled => Vision is not null || Embeddings is not null;

    /// <summary>
    /// Set when these settings come from the owner's stored provider settings rather than deployment configuration, so the
    /// Deep worker keeps polling while the owner has no provider turned on.
    /// </summary>
    internal bool IsOwnerManaged { get; init; }

    /// <summary>Builds the one fixed HTTP route allowed for this configured provider.</summary>
    private static DeepProvider? ReadProvider(Func<string, string?> read, string name, string route)
    {
        var baseUrl = read($"{name}:BaseUrl");
        var model = read($"{name}:Model");
        var key = read($"{name}:ApiKey");
        var allowPrivateHttp = ReadFlag(read($"{name}:AllowPrivateHttp"));
        if (baseUrl is null && model is null && key is null && !allowPrivateHttp)
        {
            return null;
        }
        var canonicalBase = CanonicalizeBaseUrl(baseUrl, allowPrivateHttp && key is null) ??
            throw new InvalidOperationException($"DeepEnrichment:{name}:BaseUrl must be an HTTPS API base URL without credentials, query or fragment. Private HTTP requires explicit opt-in and no key.");
        if (!IsValidModel(model) || key is not null && !IsValidApiKey(key))
        {
            throw new InvalidOperationException($"DeepEnrichment:{name} has a missing or invalid model or API key.");
        }
        return new DeepProvider(new Uri(canonicalBase, route), model!, key);
    }

    /// <summary>
    /// Returns the canonical API base (IDN host without a trailing dot, path ending in a slash), or null if the URL has
    /// credentials, a query, a fragment, unsafe characters, or uses HTTP when <paramref name="allowHttp" /> is false.
    /// </summary>
    internal static Uri? CanonicalizeBaseUrl(string? baseUrl, bool allowHttp)
    {
        if (baseUrl is not { Length: <= 2048 } || !Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https") || uri.HostNameType is UriHostNameType.Unknown or UriHostNameType.Basic ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0 ||
            baseUrl.Any(character => char.IsControl(character) || char.IsWhiteSpace(character) || character == '\\') ||
            (uri.Scheme == "http" && !allowHttp))
        {
            return null;
        }
        return new UriBuilder(uri) { Host = uri.IdnHost.TrimEnd('.'), Path = uri.AbsolutePath.TrimEnd('/') + "/" }.Uri;
    }

    /// <summary>Accepts a trimmed wire model name of at most 256 characters without control characters.</summary>
    internal static bool IsValidModel(string? model) =>
        !string.IsNullOrWhiteSpace(model) && model.Length <= 256 && model == model.Trim() && !model.Any(char.IsControl);

    /// <summary>Accepts a bearer credential of 1 to 1,024 printable ASCII characters without spaces.</summary>
    internal static bool IsValidApiKey(string key) =>
        key.Length is >= 1 and <= 1024 && !key.Any(character => character <= ' ' || character >= '\u007f');

    /// <summary>Rejects misspelled opt-in flags instead of treating them as defaults.</summary>
    private static bool ReadFlag(string? value) => bool.TryParse(value ?? "false", out var enabled) ? enabled :
        throw new InvalidOperationException("DeepEnrichment flags must be true or false.");

    /// <summary>Separates provider identity from both the wire model name and any credential.</summary>
    private static string Fingerprint(params object?[] parts) =>
        Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(parts)));
}

/// <summary>A fixed provider operation whose string representation omits the key.</summary>
internal sealed class DeepProvider(Uri endpoint, string model, string? apiKey)
{
    /// <summary>Canonical HTTPS or opt-in private HTTP endpoint for this operation.</summary>
    internal Uri Endpoint { get; } = endpoint;

    /// <summary>Exact model identifier sent to the provider.</summary>
    internal string Model { get; } = model;

    /// <summary>Optional bearer credential for HTTPS requests.</summary>
    internal string? ApiKey { get; } = apiKey;
}
