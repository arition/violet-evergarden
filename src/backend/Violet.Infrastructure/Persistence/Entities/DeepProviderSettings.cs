namespace Violet.Infrastructure.Persistence.Entities;

/// <summary>
/// The owner's Deep Enrichment provider choice, used only when the deployment allows owner-managed providers. API keys are stored
/// encrypted with the deployment's Data Protection key ring and are never returned to a client.
/// </summary>
public sealed class DeepProviderSettings
{
    internal const int SingletonId = 1;

    /// <summary>Identifies the singleton row.</summary>
    public int Id { get; init; } = SingletonId;

    /// <summary>Revision written to <c>deep_index_state</c> when these settings were saved; it only increases.</summary>
    public long Revision { get; set; }

    /// <summary>Canonical vision API base URL from the operator allowlist, or null when vision is off.</summary>
    public string? VisionBaseUrl { get; set; }

    /// <summary>Exact vision model name sent to the provider.</summary>
    public string? VisionModel { get; set; }

    /// <summary>Data Protection payload of the vision API key, bound to <see cref="VisionBaseUrl" />.</summary>
    public byte[]? VisionApiKey { get; set; }

    /// <summary>Canonical embedding API base URL from the operator allowlist, or null when embeddings are off.</summary>
    public string? EmbeddingsBaseUrl { get; set; }

    /// <summary>Exact embedding model name sent to the provider.</summary>
    public string? EmbeddingsModel { get; set; }

    /// <summary>Data Protection payload of the embedding API key, bound to <see cref="EmbeddingsBaseUrl" />.</summary>
    public byte[]? EmbeddingsApiKey { get; set; }

    /// <summary>Expected embedding vector length.</summary>
    public int? EmbeddingsDimensions { get; set; }

    /// <summary>Whether embedding requests include the <c>dimensions</c> field.</summary>
    public bool EmbeddingsSendDimensions { get; set; }

    /// <summary>Whether the owner allows Violet to send search queries to the embedding provider.</summary>
    public bool EmbeddingsSendSearchQueries { get; set; }

    /// <summary>Database time of the last save.</summary>
    public DateTimeOffset UpdatedAt { get; set; }
}
