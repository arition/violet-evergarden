using System.Globalization;
using Violet.Infrastructure.Enrichment;

namespace Violet.Infrastructure.Search;

/// <summary>Startup settings for Vault ranking and deployment-managed query embeddings.</summary>
public sealed class HybridSearchOptions
{
    /// <summary>Validates the Vault multiplier and the separate provider opt-in at startup.</summary>
    public HybridSearchOptions(Func<string, string?> read)
    {
        if (!bool.TryParse(read("AllowExternalQueryEmbeddings") ?? "false", out var canSendQueryEmbeddings))
        {
            throw new InvalidOperationException("HybridSearch:AllowExternalQueryEmbeddings must be true or false.");
        }
        AllowExternalQueryEmbeddings = canSendQueryEmbeddings;
        if (read("VaultBoost") is { } boost)
        {
            if (!double.TryParse(boost, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var multiplier) ||
                !double.IsFinite(multiplier) || multiplier is < 1 or > 2)
            {
                throw new InvalidOperationException("HybridSearch:VaultBoost must be from 1 to 2.");
            }
            VaultBoost = multiplier;
        }
    }

    /// <summary>Whether a deployment-managed embedding provider may receive search terms.</summary>
    internal bool AllowExternalQueryEmbeddings { get; }

    /// <summary>Owner-managed providers use the query preference saved in Settings instead of the deployment flag.</summary>
    internal bool CanSendSearchQueries(DeepEnrichmentOptions deepEnrichment) =>
        deepEnrichment.IsOwnerManaged ? deepEnrichment.SendSearchQueries : AllowExternalQueryEmbeddings;

    /// <summary>Multiplier applied to a Vault item's RRF score.</summary>
    internal double VaultBoost { get; } = 1.2;
}
