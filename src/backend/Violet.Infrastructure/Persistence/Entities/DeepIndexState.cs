namespace Violet.Infrastructure.Persistence.Entities;

/// <summary>The active Deep Enrichment deployment and rebuild generation, stored without provider URLs or keys.</summary>
internal sealed class DeepIndexState
{
    internal const int SingletonId = 1;

    /// <summary>Identifies the singleton coordination row.</summary>
    public int Id { get; init; }

    /// <summary>Operator-supplied revision monotonic across deployments.</summary>
    public long Revision { get; init; }

    /// <summary>Fingerprint of the active non-secret provider settings.</summary>
    public required string Signature { get; init; }

    /// <summary>Identity of the active embedding space, or null when embeddings are off.</summary>
    public string? ModelId { get; init; }

    /// <summary>Expected length of each active text embedding.</summary>
    public int? Dimensions { get; init; }

    /// <summary>Jobs from an earlier generation are eligible for background processing again.</summary>
    public long Generation { get; init; }

    /// <summary>Database time of the last accepted manual rebuild.</summary>
    public DateTimeOffset? LastRebuildAt { get; init; }
}
