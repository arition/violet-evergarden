using System.Data;
using System.Globalization;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Violet.Infrastructure.Persistence;
using Violet.Infrastructure.Persistence.Entities;
using Violet.Infrastructure.Search;

namespace Violet.Infrastructure.Enrichment;

/// <summary>Where this API process takes its Deep Enrichment provider settings from.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<DeepProviderManagement>))]
public enum DeepProviderManagement
{
    /// <summary>Deployment configuration with an operator revision.</summary>
    Deployment,

    /// <summary>The owner picks endpoints from the operator's allowlist and saves them in the database.</summary>
    Owner,

    /// <summary>The deployment configuration is invalid, so Deep Enrichment stays off on this process.</summary>
    Unavailable,
}

/// <summary>Whether the configured providers are running.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<DeepProviderStatus>))]
public enum DeepProviderStatus
{
    /// <summary>No provider is configured.</summary>
    Off,

    /// <summary>The configured providers are the active deployment and can run jobs and searches.</summary>
    Active,

    /// <summary>Another revision is active, so this configuration runs no jobs or searches.</summary>
    Inactive,

    /// <summary>
    /// The stored settings cannot be used on this process: an endpoint left the operator allowlist or an API key cannot be
    /// decrypted with the current key ring.
    /// </summary>
    Blocked,
}

/// <summary>What the owner sends to replace both provider choices. A null provider turns that operation off.</summary>
public sealed record DeepProviderSettingsInput(DeepProviderInput? Vision, DeepProviderInput? Embeddings);

/// <summary>
/// One provider choice. <paramref name="ApiKeyAction" /> is <c>keep</c>, <c>replace</c> (with <paramref name="ApiKey" />), or
/// <c>clear</c>. A kept key stays bound to the endpoint it was entered for.
/// </summary>
public sealed record DeepProviderInput(string? BaseUrl, string? Model, int? Dimensions, bool? SendDimensions, string? ApiKeyAction,
    string? ApiKey);

/// <summary>Provider settings as shown to the owner. API keys are reported only as present or absent.</summary>
public sealed record DeepProviderSettingsView(DeepProviderManagement Management, DeepProviderStatus Status, long? Revision,
    DateTimeOffset? LastRebuildAt, bool CanStoreApiKeys, IReadOnlyList<string> AllowedBaseUrls, DeepProviderView? Vision,
    DeepProviderView? Embeddings, bool SendsSearchQueries);

/// <summary>
/// One configured provider without its credential. Deployment-managed providers report only the endpoint origin in
/// <paramref name="BaseUrl" /> so any token embedded in a deployment URL path is never echoed.
/// </summary>
public sealed record DeepProviderView(string BaseUrl, string Model, int? Dimensions, bool? SendDimensions, bool HasApiKey);

/// <summary>A provider settings change the server refused. A conflict means the deployment, not the input, prevents it.</summary>
public sealed class DeepProviderSettingsRejectedException(string message, bool isConflict = false) : Exception(message)
{
    /// <summary>Whether deployment configuration rather than the request prevented the change.</summary>
    public bool IsConflict { get; } = isConflict;
}

/// <summary>Encrypts owner-entered provider API keys with the deployment's durable Data Protection key ring.</summary>
public interface IDeepProviderKeyRing
{
    /// <summary>Whether the operator configured a key ring directory that still exists.</summary>
    bool IsAvailable { get; }

    /// <summary>Encrypts a key so it can be decrypted only for the same provider operation and canonical base URL.</summary>
    byte[] Protect(string provider, string baseUrl, string apiKey);

    /// <summary>Decrypts a key stored for this provider operation and canonical base URL.</summary>
    string Unprotect(string provider, string baseUrl, byte[] protectedKey);
}

/// <summary>The key ring cannot protect or read a provider API key.</summary>
public sealed class DeepProviderKeyUnavailableException : Exception;

/// <summary>
/// Resolves the current provider settings snapshot. Deployment settings are fixed for the process. Owner-managed settings live
/// in <c>deep_provider_settings</c>: each save takes a revision above every earlier one, activates it in
/// <c>deep_index_state</c> in the same transaction, and other processes pick it up on their next refresh. Workers and
/// searches still check the active revision and signature in PostgreSQL, so a process holding an older snapshot cannot claim
/// jobs, commit output, or send search queries.
/// </summary>
public sealed class DeepEnrichmentSettings
{
    private const int MaxAllowedBaseUrls = 32;
    private const string VisionName = "Vision";
    private const string EmbeddingsName = "Embeddings";

    /// <summary>Deployment provider keys that must stay unset when the owner manages providers.</summary>
    private static readonly string[] DeploymentKeys =
    [
        "Revision", "Vision:BaseUrl", "Vision:Model", "Vision:ApiKey", "Vision:AllowPrivateHttp", "Embeddings:BaseUrl",
        "Embeddings:Model", "Embeddings:ApiKey", "Embeddings:AllowPrivateHttp", "Embeddings:Dimensions", "Embeddings:SendDimensions",
    ];

    private readonly IDeepProviderKeyRing keyRing;
    private readonly ILogger logger;
    private readonly Lock gate = new();
    private volatile DeepEnrichmentOptions current;
    private long loadedRevision;
    private long reportedBlockedRevision;

    /// <summary>
    /// Reads settings under <c>DeepEnrichment</c>. Any <c>OwnerSettings:AllowedBaseUrls</c> entry turns on owner management, which
    /// cannot be combined with deployment provider settings. Invalid configuration leaves Deep Enrichment off without
    /// stopping capture, keyword search, or Local inference.
    /// </summary>
    public DeepEnrichmentSettings(Func<string, string?> read, IDeepProviderKeyRing keyRing, ILogger logger)
    {
        this.keyRing = keyRing;
        this.logger = logger;
        current = Disabled(isOwnerManaged: false);
        if (read("OwnerSettings:AllowedBaseUrls:0") is null)
        {
            try
            {
                current = new DeepEnrichmentOptions(read);
                Management = DeepProviderManagement.Deployment;
            }
            catch (InvalidOperationException exception)
            {
                Disable(exception.Message);
            }
            return;
        }
        if (!bool.TryParse(read("OwnerSettings:AllowPrivateHttp") ?? "false", out var allowPrivateHttp))
        {
            Disable("DeepEnrichment:OwnerSettings:AllowPrivateHttp must be true or false.");
            return;
        }
        var allowed = new List<string>();
        for (var index = 0; read($"OwnerSettings:AllowedBaseUrls:{index}") is { } entry; index++)
        {
            if (index >= MaxAllowedBaseUrls || DeepEnrichmentOptions.CanonicalizeBaseUrl(entry) is not { } canonical ||
                canonical.Scheme == "http" && !allowPrivateHttp)
            {
                Disable($"DeepEnrichment:OwnerSettings:AllowedBaseUrls must list at most {MaxAllowedBaseUrls} HTTPS API base URLs without credentials, query or fragment. HTTP entries also need DeepEnrichment:OwnerSettings:AllowPrivateHttp.");
                return;
            }
            allowed.Add(canonical.AbsoluteUri);
        }
        if (DeploymentKeys.Any(key => read(key) is not null))
        {
            Disable("Remove the DeepEnrichment revision and provider settings to let the owner manage providers.");
            return;
        }
        AllowedBaseUrls = [.. allowed.Distinct(StringComparer.Ordinal)];
        Management = DeepProviderManagement.Owner;
        current = Disabled(isOwnerManaged: true);
    }

    /// <summary>Where this process takes provider settings from.</summary>
    public DeepProviderManagement Management { get; private set; } = DeepProviderManagement.Unavailable;

    /// <summary>Canonical base URLs the owner may choose, in operator order. Empty unless the owner manages providers.</summary>
    public IReadOnlyList<string> AllowedBaseUrls { get; } = [];

    /// <summary>The newest snapshot this process has loaded.</summary>
    public DeepEnrichmentOptions Current => current;

    /// <summary>Loads newer owner-managed settings, if any. Does nothing for deployment settings.</summary>
    public async Task RefreshAsync(VioletDbContext db, CancellationToken cancellationToken)
    {
        if (Management == DeepProviderManagement.Owner)
        {
            Apply(await db.DeepProviderSettings.AsNoTracking().SingleOrDefaultAsync(cancellationToken));
        }
    }

    /// <summary>Describes the settings and whether they run, reading the stored row and the active deployment together.</summary>
    public async Task<DeepProviderSettingsView> DescribeAsync(VioletDbContext db, HybridSearchOptions search, CancellationToken cancellationToken)
    {
        DeepProviderView? vision = null;
        DeepProviderView? embeddings = null;
        long? revision = null;
        var isBlocked = false;
        if (Management == DeepProviderManagement.Owner)
        {
            var row = await db.DeepProviderSettings.AsNoTracking().SingleOrDefaultAsync(cancellationToken);
            Apply(row);
            if (row is not null)
            {
                revision = row.Revision;
                vision = row.VisionBaseUrl is null ? null : new DeepProviderView(row.VisionBaseUrl, row.VisionModel!, null, null, row.VisionApiKey is not null);
                embeddings = row.EmbeddingsBaseUrl is null ? null : new DeepProviderView(row.EmbeddingsBaseUrl, row.EmbeddingsModel!,
                    row.EmbeddingsDimensions, row.EmbeddingsSendDimensions, row.EmbeddingsApiKey is not null);
                isBlocked = Current.Revision < row.Revision;
            }
        }
        else if (Management == DeepProviderManagement.Deployment && Current is { Revision: > 0 } deployed)
        {
            revision = deployed.Revision;
            // Omit the path of a deployment URL so an operator-configured path token never leaves the server.
            vision = deployed.Vision is { } provider ? new DeepProviderView(provider.Endpoint.GetLeftPart(UriPartial.Authority),
                provider.Model, null, null, provider.ApiKey is not null) : null;
            embeddings = deployed.Embeddings is { } embedder ? new DeepProviderView(embedder.Endpoint.GetLeftPart(UriPartial.Authority),
                embedder.Model, deployed.Dimensions, deployed.SendDimensions, embedder.ApiKey is not null) : null;
        }
        var options = Current;
        var state = await db.Set<DeepIndexState>().AsNoTracking().SingleAsync(cancellationToken);
        var status = vision is null && embeddings is null ? DeepProviderStatus.Off
            : isBlocked ? DeepProviderStatus.Blocked
            : state.Revision == options.Revision && state.Signature == options.Signature ? DeepProviderStatus.Active
            : DeepProviderStatus.Inactive;
        return new DeepProviderSettingsView(Management, status, revision, state.LastRebuildAt,
            Management == DeepProviderManagement.Owner && keyRing.IsAvailable, AllowedBaseUrls, vision, embeddings,
            search.AllowExternalQueryEmbeddings);
    }

    /// <summary>
    /// Replaces the owner-managed providers and activates them under a new revision. A changed endpoint, model, dimension or
    /// dimension flag schedules every Vault item for background re-indexing; a key change alone does not.
    /// </summary>
    public async Task SaveAsync(VioletDbContext db, DeepProviderSettingsInput input, CancellationToken cancellationToken)
    {
        if (Management != DeepProviderManagement.Owner)
        {
            throw new DeepProviderSettingsRejectedException("The deployment configuration manages Deep Enrichment providers on this server.", isConflict: true);
        }
        var vision = ParseProvider(input.Vision, VisionName);
        var embeddings = ParseProvider(input.Embeddings, EmbeddingsName);
        // Encrypt before taking the deployment lock; the first use of a key ring can write a key file.
        var visionReplacement = Protect(vision, VisionName);
        var embeddingsReplacement = Protect(embeddings, EmbeddingsName);

        await using (var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken))
        {
            // The deployment row lock serializes saves with each other and with deployment reconciliation.
            var activeRevision = (await db.Database.SqlQuery<long>($"""
                SELECT revision AS "Value" FROM deep_index_state WHERE id = {DeepIndexState.SingletonId} FOR UPDATE
                """).ToArrayAsync(cancellationToken)).Single();
            var row = await db.DeepProviderSettings.SingleOrDefaultAsync(cancellationToken);
            var revision = Math.Max(activeRevision, row?.Revision ?? 0) + 1;
            row ??= db.DeepProviderSettings.Add(new DeepProviderSettings()).Entity;
            var visionKey = ResolveKey(vision, row.VisionBaseUrl, row.VisionApiKey, visionReplacement);
            var embeddingsKey = ResolveKey(embeddings, row.EmbeddingsBaseUrl, row.EmbeddingsApiKey, embeddingsReplacement);
            row.Revision = revision;
            row.VisionBaseUrl = vision?.BaseUrl;
            row.VisionModel = vision?.Model;
            row.VisionApiKey = visionKey;
            row.EmbeddingsBaseUrl = embeddings?.BaseUrl;
            row.EmbeddingsModel = embeddings?.Model;
            row.EmbeddingsApiKey = embeddingsKey;
            row.EmbeddingsDimensions = embeddings?.Dimensions;
            row.EmbeddingsSendDimensions = embeddings?.SendDimensions ?? false;
            row.UpdatedAt = DateTimeOffset.UtcNow;
            // Keys are not part of the deployment signature, so the snapshot used for activation does not decrypt them.
            var activated = Build(row, visionKey: null, embeddingsKey: null);
            await db.SaveChangesAsync(cancellationToken);
            await new DeepEnrichmentIndex(db, activated).ReconcileAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        await RefreshAsync(db, cancellationToken);
    }

    /// <summary>Validates one provider choice against the allowlist and the same rules as deployment settings.</summary>
    private ParsedProvider? ParseProvider(DeepProviderInput? input, string name)
    {
        if (input is null)
        {
            return null;
        }
        var label = name == VisionName ? "vision" : "embedding";
        if (DeepEnrichmentOptions.CanonicalizeBaseUrl(input.BaseUrl)?.AbsoluteUri is not { } baseUrl ||
            !AllowedBaseUrls.Contains(baseUrl, StringComparer.Ordinal))
        {
            throw new DeepProviderSettingsRejectedException($"Choose a {label} endpoint from the allowed list.");
        }
        if (!DeepEnrichmentOptions.IsValidModel(input.Model))
        {
            throw new DeepProviderSettingsRejectedException($"Enter the {label} model name: up to 256 characters, without leading or trailing spaces.");
        }
        int? dimensions = null;
        if (name == EmbeddingsName)
        {
            if (input.Dimensions is not (>= 1 and <= DeepEnrichmentOptions.MaxDimensions))
            {
                throw new DeepProviderSettingsRejectedException($"Enter embedding dimensions from 1 to {DeepEnrichmentOptions.MaxDimensions:N0}.");
            }
            dimensions = input.Dimensions;
        }
        else if (input.Dimensions is not null || input.SendDimensions is not null)
        {
            throw new DeepProviderSettingsRejectedException("Vision settings do not take dimensions.");
        }
        var action = input.ApiKeyAction switch
        {
            "keep" => ApiKeyAction.Keep,
            "replace" => ApiKeyAction.Replace,
            "clear" => ApiKeyAction.Clear,
            _ => throw new DeepProviderSettingsRejectedException($"Choose whether to keep, replace, or clear the {label} API key."),
        };
        if (action != ApiKeyAction.Replace && input.ApiKey is not null)
        {
            throw new DeepProviderSettingsRejectedException("Send an API key only when replacing it.");
        }
        if (action == ApiKeyAction.Replace)
        {
            if (input.ApiKey is not { } key || !DeepEnrichmentOptions.IsValidApiKey(key))
            {
                throw new DeepProviderSettingsRejectedException("Enter an API key of 1 to 1,024 printable ASCII characters without spaces.");
            }
            if (baseUrl.StartsWith("http:", StringComparison.Ordinal))
            {
                throw new DeepProviderSettingsRejectedException("API keys are sent only over HTTPS. Clear the key for a private HTTP endpoint.");
            }
        }
        return new ParsedProvider(baseUrl, input.Model!, dimensions, input.SendDimensions ?? false, action, input.ApiKey);
    }

    /// <summary>Encrypts a replacement key, refusing when the operator has not configured key storage.</summary>
    private byte[]? Protect(ParsedProvider? provider, string name)
    {
        if (provider is not { KeyAction: ApiKeyAction.Replace, ReplacementKey: { } key })
        {
            return null;
        }
        if (!keyRing.IsAvailable)
        {
            throw new DeepProviderSettingsRejectedException(
                "This server has no key storage for provider API keys. Ask the operator to set DeepEnrichment__OwnerSettings__KeyDirectory, or choose an endpoint that needs no key.",
                isConflict: true);
        }
        return keyRing.Protect(name, provider.BaseUrl, key);
    }

    /// <summary>Keeps a stored key only for the endpoint it was entered for, so a key never follows a changed endpoint.</summary>
    private static byte[]? ResolveKey(ParsedProvider? provider, string? storedBaseUrl, byte[]? storedKey, byte[]? replacement)
    {
        if (provider is null || provider.KeyAction == ApiKeyAction.Clear)
        {
            return null;
        }
        if (provider.KeyAction == ApiKeyAction.Replace || storedKey is null)
        {
            return replacement;
        }
        return storedBaseUrl == provider.BaseUrl ? storedKey
            : throw new DeepProviderSettingsRejectedException("Enter the API key again, or clear it, when you change the endpoint.");
    }

    /// <summary>Loads a stored row that is newer than the current snapshot. A row that cannot be used turns providers off.</summary>
    private void Apply(DeepProviderSettings? row)
    {
        var revision = row?.Revision ?? 0;
        if (row is null || revision <= Volatile.Read(ref loadedRevision))
        {
            return;
        }
        DeepEnrichmentOptions? loaded = null;
        string? blockedReason = null;
        if (!IsAllowed(row.VisionBaseUrl) || !IsAllowed(row.EmbeddingsBaseUrl))
        {
            blockedReason = "a saved endpoint is no longer on the operator allowlist";
        }
        else
        {
            try
            {
                loaded = Build(row, Unprotect(VisionName, row.VisionBaseUrl, row.VisionApiKey),
                    Unprotect(EmbeddingsName, row.EmbeddingsBaseUrl, row.EmbeddingsApiKey));
            }
            catch (DeepProviderKeyUnavailableException)
            {
                blockedReason = "a saved API key cannot be decrypted with the configured key ring";
            }
            catch (InvalidOperationException)
            {
                blockedReason = "the saved settings are invalid";
            }
        }
        lock (gate)
        {
            if (revision <= loadedRevision)
            {
                return;
            }
            if (loaded is not null)
            {
                current = loaded;
                Volatile.Write(ref loadedRevision, revision);
                return;
            }
            // Stop using older settings, and try this revision again on the next refresh in case the key ring returns.
            current = Disabled(isOwnerManaged: true);
            if (reportedBlockedRevision != revision)
            {
                reportedBlockedRevision = revision;
                logger.LogWarning("Deep Enrichment revision {Revision} is not used because {Reason}.", revision, blockedReason);
            }
        }
    }

    /// <summary>Checks that a stored endpoint is still allowed by the operator.</summary>
    private bool IsAllowed(string? baseUrl) => baseUrl is null || AllowedBaseUrls.Contains(baseUrl, StringComparer.Ordinal);

    /// <summary>Decrypts a stored key, if there is one.</summary>
    private string? Unprotect(string name, string? baseUrl, byte[]? protectedKey) =>
        protectedKey is null || baseUrl is null ? null : keyRing.Unprotect(name, baseUrl, protectedKey);

    /// <summary>Builds a snapshot through the deployment validator so both sources share endpoint, model and key rules.</summary>
    private static DeepEnrichmentOptions Build(DeepProviderSettings row, string? visionKey, string? embeddingsKey)
    {
        var values = new Dictionary<string, string?>
        {
            ["Revision"] = row.Revision.ToString(CultureInfo.InvariantCulture),
            ["Vision:BaseUrl"] = row.VisionBaseUrl,
            ["Vision:Model"] = row.VisionModel,
            ["Vision:ApiKey"] = visionKey,
            // Only operator-allowed HTTP endpoints reach this point.
            ["Vision:AllowPrivateHttp"] = IsHttp(row.VisionBaseUrl) ? "true" : null,
            ["Embeddings:BaseUrl"] = row.EmbeddingsBaseUrl,
            ["Embeddings:Model"] = row.EmbeddingsModel,
            ["Embeddings:ApiKey"] = embeddingsKey,
            ["Embeddings:AllowPrivateHttp"] = IsHttp(row.EmbeddingsBaseUrl) ? "true" : null,
            ["Embeddings:Dimensions"] = row.EmbeddingsDimensions?.ToString(CultureInfo.InvariantCulture),
            ["Embeddings:SendDimensions"] = row.EmbeddingsBaseUrl is null ? null : row.EmbeddingsSendDimensions ? "true" : "false",
        };
        return new DeepEnrichmentOptions(values.GetValueOrDefault) { IsOwnerManaged = true };
    }

    /// <summary>Identifies a stored HTTP endpoint.</summary>
    private static bool IsHttp(string? baseUrl) => baseUrl?.StartsWith("http:", StringComparison.Ordinal) == true;

    /// <summary>A snapshot with no providers.</summary>
    private static DeepEnrichmentOptions Disabled(bool isOwnerManaged) => new(_ => null) { IsOwnerManaged = isOwnerManaged };

    /// <summary>Leaves Deep Enrichment off on this process and logs why, without configuration values.</summary>
    private void Disable(string reason)
    {
        Management = DeepProviderManagement.Unavailable;
        logger.LogWarning("Deep Enrichment is disabled: {Reason}", reason);
    }

    /// <summary>How the owner wants a provider's API key handled.</summary>
    private enum ApiKeyAction
    {
        Keep,
        Replace,
        Clear,
    }

    /// <summary>A validated provider choice with a canonical, allowlisted base URL.</summary>
    private sealed record ParsedProvider(string BaseUrl, string Model, int? Dimensions, bool SendDimensions, ApiKeyAction KeyAction,
        string? ReplacementKey);
}
