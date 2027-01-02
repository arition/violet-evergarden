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

    /// <summary>The owner saves provider settings in the database.</summary>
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

    /// <summary>The stored settings are invalid or this process cannot decrypt a saved API key.</summary>
    Blocked,
}

/// <summary>
/// Owner-submitted provider settings. A null provider turns that operation off; enabled embeddings receive search queries unless
/// <paramref name="SendsSearchQueries" /> is false.
/// </summary>
public sealed record DeepProviderSettingsInput(DeepProviderInput? Vision, DeepProviderInput? Embeddings, bool? SendsSearchQueries = null);

/// <summary>
/// One provider choice. <paramref name="ApiKeyAction" /> is <c>keep</c>, <c>replace</c> (with <paramref name="ApiKey" />), or
/// <c>clear</c>. A kept key stays bound to the endpoint it was entered for.
/// </summary>
public sealed record DeepProviderInput(string? BaseUrl, string? Model, int? Dimensions, bool? SendDimensions, string? ApiKeyAction,
    string? ApiKey);

/// <summary>Provider settings as shown to the owner. API keys are reported only as present or absent.</summary>
public sealed record DeepProviderSettingsView(DeepProviderManagement Management, DeepProviderStatus Status, long? Revision,
    DateTimeOffset? LastRebuildAt, bool CanStoreApiKeys, DeepProviderView? Vision,
    DeepProviderView? Embeddings, bool SendsSearchQueries);

/// <summary>
/// One configured provider without its credential. Deployment-managed providers report only the endpoint origin in
/// <paramref name="BaseUrl" /> so any token embedded in a deployment URL path is never echoed.
/// </summary>
public sealed record DeepProviderView(string BaseUrl, string Model, int? Dimensions, bool? SendDimensions, bool HasApiKey);

/// <summary>Thrown when a provider settings save fails validation or conflicts with server state.</summary>
public sealed class DeepProviderSettingsRejectedException(string message, bool isConflict = false) : Exception(message)
{
    /// <summary>True when server configuration or unavailable key storage blocks the save; false when the submitted input is invalid.</summary>
    public bool IsConflict { get; } = isConflict;
}

/// <summary>Encrypts owner-entered provider API keys with a persistent Data Protection key ring.</summary>
public interface IDeepProviderKeyRing
{
    /// <summary>Whether this process can store provider keys.</summary>
    bool IsAvailable { get; }

    /// <summary>Encrypts a key so it can be decrypted only for the same provider operation and canonical base URL.</summary>
    byte[] Protect(string provider, string baseUrl, string apiKey);

    /// <summary>Decrypts a key stored for this provider operation and canonical base URL.</summary>
    string Unprotect(string provider, string baseUrl, byte[] protectedKey);
}

/// <summary>Thrown when the key ring cannot protect or decrypt a provider API key.</summary>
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
    private const string VisionProvider = "Vision";
    private const string EmbeddingsProvider = "Embeddings";

    /// <summary>Deployment provider keys that must stay unset when the owner manages providers.</summary>
    private static readonly string[] DeploymentKeys =
    [
        "Revision", "Vision:BaseUrl", "Vision:Model", "Vision:ApiKey", "Embeddings:BaseUrl",
        "Embeddings:Model", "Embeddings:ApiKey", "Embeddings:Dimensions", "Embeddings:SendDimensions",
    ];

    private readonly IDeepProviderKeyRing keyRing;
    private readonly ILogger logger;
    private readonly Lock gate = new();
    private volatile DeepEnrichmentOptions current;
    private long loadedRevision;
    private long reportedBlockedRevision;

    /// <summary>Selects owner management unless deployment provider keys are present; invalid deployment settings mark enrichment unavailable.</summary>
    public DeepEnrichmentSettings(Func<string, string?> read, IDeepProviderKeyRing keyRing, ILogger logger)
    {
        this.keyRing = keyRing;
        this.logger = logger;
        if (!DeploymentKeys.Any(key => read(key) is not null))
        {
            Management = DeepProviderManagement.Owner;
            current = DisabledOptions(isOwnerManaged: true);
            return;
        }
        try
        {
            current = new DeepEnrichmentOptions(read);
            Management = DeepProviderManagement.Deployment;
        }
        catch (InvalidOperationException exception)
        {
            Management = DeepProviderManagement.Unavailable;
            current = DisabledOptions(isOwnerManaged: false);
            logger.LogWarning("Deep Enrichment is disabled: {Reason}", exception.Message);
        }
    }

    /// <summary>Where this process takes provider settings from.</summary>
    public DeepProviderManagement Management { get; }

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
        var sendsSearchQueries = search.AllowExternalQueryEmbeddings;
        if (Management == DeepProviderManagement.Owner)
        {
            var row = await db.DeepProviderSettings.AsNoTracking().SingleOrDefaultAsync(cancellationToken);
            Apply(row);
            sendsSearchQueries = row?.EmbeddingsSendSearchQueries ?? false;
            if (row is not null)
            {
                revision = row.Revision;
                vision = DescribeStoredProvider(row.VisionBaseUrl, row.VisionModel, row.VisionApiKey);
                embeddings = DescribeStoredProvider(row.EmbeddingsBaseUrl, row.EmbeddingsModel, row.EmbeddingsApiKey,
                    row.EmbeddingsDimensions, row.EmbeddingsSendDimensions);
                isBlocked = Current.Revision < row.Revision;
            }
        }
        else if (Management == DeepProviderManagement.Deployment && Current is { Revision: > 0 } deployed)
        {
            revision = deployed.Revision;
            vision = DescribeDeployedProvider(deployed.Vision);
            embeddings = DescribeDeployedProvider(deployed.Embeddings, deployed.Dimensions, deployed.SendDimensions);
        }
        var state = await db.Set<DeepIndexState>().AsNoTracking().SingleAsync(cancellationToken);
        var status = ResolveStatus(vision is not null || embeddings is not null, isBlocked, Current, state);
        return new DeepProviderSettingsView(Management, status, revision, state.LastRebuildAt,
            Management == DeepProviderManagement.Owner && keyRing.IsAvailable, vision, embeddings, sendsSearchQueries);
    }

    /// <summary>
    /// Replaces the owner-managed providers and activates them under a new revision. A changed endpoint, model, dimension or
    /// dimension flag schedules every Vault item for background re-indexing. Keys and query preferences do not affect the index.
    /// </summary>
    public async Task SaveAsync(VioletDbContext db, DeepProviderSettingsInput input, CancellationToken cancellationToken)
    {
        if (Management != DeepProviderManagement.Owner)
        {
            throw new DeepProviderSettingsRejectedException("The deployment configuration manages Deep Enrichment providers on this server.", isConflict: true);
        }
        var vision = ParseProvider(input.Vision, VisionProvider);
        var embeddings = ParseProvider(input.Embeddings, EmbeddingsProvider);
        // Encrypt before taking the deployment lock; the first use of a key ring can write a key file.
        var visionReplacementKey = ProtectReplacementKey(vision, VisionProvider);
        var embeddingsReplacementKey = ProtectReplacementKey(embeddings, EmbeddingsProvider);

        await using (var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken))
        {
            // The deployment row lock serializes saves with each other and with deployment reconciliation.
            var activeRevision = (await db.Database.SqlQuery<long>($"""
                SELECT revision AS "Value" FROM deep_index_state WHERE id = {DeepIndexState.SingletonId} FOR UPDATE
                """).ToArrayAsync(cancellationToken)).Single();
            var row = await db.DeepProviderSettings.SingleOrDefaultAsync(cancellationToken);
            var revision = Math.Max(activeRevision, row?.Revision ?? 0) + 1;
            row ??= db.DeepProviderSettings.Add(new DeepProviderSettings()).Entity;
            var visionKey = ResolveStoredKey(vision, row.VisionBaseUrl, row.VisionApiKey, visionReplacementKey);
            var embeddingsKey = ResolveStoredKey(embeddings, row.EmbeddingsBaseUrl, row.EmbeddingsApiKey, embeddingsReplacementKey);
            row.Revision = revision;
            row.VisionBaseUrl = vision?.BaseUrl;
            row.VisionModel = vision?.Model;
            row.VisionApiKey = visionKey;
            row.EmbeddingsBaseUrl = embeddings?.BaseUrl;
            row.EmbeddingsModel = embeddings?.Model;
            row.EmbeddingsApiKey = embeddingsKey;
            row.EmbeddingsDimensions = embeddings?.Dimensions;
            row.EmbeddingsSendDimensions = embeddings?.SendDimensions ?? false;
            row.EmbeddingsSendSearchQueries = embeddings is not null && (input.SendsSearchQueries ?? true);
            row.UpdatedAt = DateTimeOffset.UtcNow;
            // Keys are not part of the deployment signature, so the snapshot used for activation does not decrypt them.
            var activatedOptions = BuildOptions(row, visionKey: null, embeddingsKey: null);
            await db.SaveChangesAsync(cancellationToken);
            await new DeepEnrichmentIndex(db, activatedOptions).ReconcileAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        }
        await RefreshAsync(db, cancellationToken);
    }

    /// <summary>Builds the owner-visible view for a stored provider, if configured.</summary>
    private static DeepProviderView? DescribeStoredProvider(string? baseUrl, string? model, byte[]? apiKey,
        int? dimensions = null, bool? sendDimensions = null) =>
        baseUrl is null ? null : new DeepProviderView(baseUrl, model!, dimensions, sendDimensions, apiKey is not null);

    /// <summary>Reports only the origin of a deployment provider URL so any operator-configured path token stays on the server.</summary>
    private static DeepProviderView? DescribeDeployedProvider(DeepProvider? provider, int? dimensions = null, bool? sendDimensions = null) =>
        provider is null
            ? null
            : new DeepProviderView(provider.Endpoint.GetLeftPart(UriPartial.Authority), provider.Model, dimensions, sendDimensions,
                provider.ApiKey is not null);

    /// <summary>Computes the runtime status of the described providers against the active index state.</summary>
    private static DeepProviderStatus ResolveStatus(bool hasProviders, bool isBlocked, DeepEnrichmentOptions options, DeepIndexState state)
    {
        if (!hasProviders)
        {
            return DeepProviderStatus.Off;
        }
        if (isBlocked)
        {
            return DeepProviderStatus.Blocked;
        }
        return state.Revision == options.Revision && state.Signature == options.Signature
            ? DeepProviderStatus.Active
            : DeepProviderStatus.Inactive;
    }

    /// <summary>Checks the endpoint, model, dimensions and key action before saving.</summary>
    private static ParsedProvider? ParseProvider(DeepProviderInput? input, string provider)
    {
        if (input is null)
        {
            return null;
        }
        var isEmbeddings = provider == EmbeddingsProvider;
        var label = isEmbeddings ? "embedding" : "vision";
        if (DeepEnrichmentOptions.CanonicalizeBaseUrl(input.BaseUrl)?.AbsoluteUri is not { } baseUrl)
        {
            throw new DeepProviderSettingsRejectedException($"Enter an HTTP or HTTPS {label} base URL without credentials, query or fragment.");
        }
        if (!DeepEnrichmentOptions.IsValidModel(input.Model))
        {
            throw new DeepProviderSettingsRejectedException($"Enter the {label} model name: up to 256 characters, without leading or trailing spaces.");
        }
        int? dimensions = null;
        if (isEmbeddings)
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
        if (action == ApiKeyAction.Replace && (input.ApiKey is not { } key || !DeepEnrichmentOptions.IsValidApiKey(key)))
        {
            throw new DeepProviderSettingsRejectedException("Enter an API key of 1 to 1,024 printable ASCII characters without spaces.");
        }
        return new ParsedProvider(baseUrl, input.Model!, dimensions, input.SendDimensions ?? false, action, input.ApiKey);
    }

    /// <summary>Encrypts a replacement key when key storage is available.</summary>
    private byte[]? ProtectReplacementKey(ParsedProvider? parsedProvider, string provider)
    {
        if (parsedProvider is not { KeyAction: ApiKeyAction.Replace, ReplacementKey: { } key })
        {
            return null;
        }
        if (!keyRing.IsAvailable)
        {
            throw new DeepProviderSettingsRejectedException(
                "Provider key storage is unavailable. Check the key directory or choose an endpoint that needs no key.",
                isConflict: true);
        }
        return keyRing.Protect(provider, parsedProvider.BaseUrl, key);
    }

    /// <summary>Keeps a stored key only for the endpoint it was entered for, so a key never follows a changed endpoint.</summary>
    private static byte[]? ResolveStoredKey(ParsedProvider? provider, string? storedBaseUrl, byte[]? storedKey, byte[]? replacementKey)
    {
        if (provider is null || provider.KeyAction == ApiKeyAction.Clear)
        {
            return null;
        }
        if (provider.KeyAction == ApiKeyAction.Replace || storedKey is null)
        {
            return replacementKey;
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
        try
        {
            loaded = BuildOptions(row, UnprotectStoredKey(VisionProvider, row.VisionBaseUrl, row.VisionApiKey),
                UnprotectStoredKey(EmbeddingsProvider, row.EmbeddingsBaseUrl, row.EmbeddingsApiKey));
        }
        catch (DeepProviderKeyUnavailableException)
        {
            blockedReason = "a saved API key cannot be decrypted with the configured key ring";
        }
        catch (InvalidOperationException)
        {
            blockedReason = "the saved settings are invalid";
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
            current = DisabledOptions(isOwnerManaged: true);
            if (reportedBlockedRevision != revision)
            {
                reportedBlockedRevision = revision;
                logger.LogWarning("Deep Enrichment revision {Revision} is not used because {Reason}.", revision, blockedReason);
            }
        }
    }

    /// <summary>Decrypts a stored key, if there is one.</summary>
    private string? UnprotectStoredKey(string provider, string? baseUrl, byte[]? protectedKey) =>
        protectedKey is null || baseUrl is null ? null : keyRing.Unprotect(provider, baseUrl, protectedKey);

    /// <summary>Builds a snapshot through the deployment validator so both sources share endpoint, model and key rules.</summary>
    private static DeepEnrichmentOptions BuildOptions(DeepProviderSettings row, string? visionKey, string? embeddingsKey) =>
        new(key => key switch
        {
            "Revision" => row.Revision.ToString(CultureInfo.InvariantCulture),
            "Vision:BaseUrl" => row.VisionBaseUrl,
            "Vision:Model" => row.VisionModel,
            "Vision:ApiKey" => visionKey,
            "Embeddings:BaseUrl" => row.EmbeddingsBaseUrl,
            "Embeddings:Model" => row.EmbeddingsModel,
            "Embeddings:ApiKey" => embeddingsKey,
            "Embeddings:Dimensions" => row.EmbeddingsDimensions?.ToString(CultureInfo.InvariantCulture),
            "Embeddings:SendDimensions" when row.EmbeddingsBaseUrl is not null => row.EmbeddingsSendDimensions ? "true" : "false",
            _ => null,
        })
        {
            IsOwnerManaged = true,
            SendSearchQueries = row.EmbeddingsSendSearchQueries,
        };

    /// <summary>Creates a disabled snapshot for the given management mode.</summary>
    private static DeepEnrichmentOptions DisabledOptions(bool isOwnerManaged) => new(_ => null) { IsOwnerManaged = isOwnerManaged };

    /// <summary>How the owner wants a provider's API key handled.</summary>
    private enum ApiKeyAction
    {
        Keep,
        Replace,
        Clear,
    }

    /// <summary>A validated provider choice with a canonical base URL.</summary>
    private sealed record ParsedProvider(string BaseUrl, string Model, int? Dimensions, bool SendDimensions, ApiKeyAction KeyAction,
        string? ReplacementKey);
}
