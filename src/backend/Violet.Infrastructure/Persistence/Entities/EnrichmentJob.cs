namespace Violet.Infrastructure.Persistence.Entities;

/// <summary>A persisted work record for an enrichment pass.</summary>
public sealed class EnrichmentJob
{
    /// <summary>Primary key for the queued job.</summary>
    public Guid Id { get; init; }

    /// <summary>Pipeline pass to execute, which determines whether <see cref="AssetId" /> or <see cref="ItemId" /> is set.</summary>
    public EnrichmentPass Pass { get; init; }

    /// <summary>Captured item targeted by a <see cref="EnrichmentPass.Deep" /> job.</summary>
    public Guid? ItemId { get; init; }

    /// <summary>Shared asset targeted by a <see cref="EnrichmentPass.Local" /> job.</summary>
    public Guid? AssetId { get; init; }

    /// <summary>Current execution status of the job.</summary>
    public EnrichmentJobState State { get; set; }

    /// <summary>Number of processing attempts made so far.</summary>
    public int AttemptCount { get; set; }

    /// <summary>Deep index generation of the last claim. Local jobs leave this at zero.</summary>
    public long DeepGeneration { get; set; }

    /// <summary>UTC timestamp when the job was first enqueued.</summary>
    public DateTimeOffset CreatedAt { get; init; }

    /// <summary>Earliest UTC timestamp at which workers may claim or retry the job.</summary>
    public DateTimeOffset AvailableAt { get; set; }

    /// <summary>Fencing token for the current running attempt.</summary>
    public Guid? LeaseId { get; set; }

    /// <summary>UTC time after which another worker may reclaim a running attempt.</summary>
    public DateTimeOffset? LeaseExpiresAt { get; set; }

    /// <summary>Diagnostic message recorded from the most recent failed attempt.</summary>
    public string? LastError { get; set; }
}

/// <summary>Local work targets a shared asset; deep work targets a captured item.</summary>
public enum EnrichmentPass
{
    /// <summary>Fast CPU pass for thumbnails, perceptual hashing, OCR, and local SigLIP vectors.</summary>
    Local,

    /// <summary>Asynchronous external model pass for VLM captions, AI tags, and text chunk embeddings.</summary>
    Deep,
}

/// <summary>The persisted state of an enrichment job.</summary>
public enum EnrichmentJobState
{
    /// <summary>Waiting for a worker once <see cref="EnrichmentJob.AvailableAt" /> is reached.</summary>
    Pending,

    /// <summary>Claimed by a worker currently executing the pass.</summary>
    Running,

    /// <summary>Finished without error.</summary>
    Completed,

    /// <summary>Stopped after exhausting retries or hitting an unrecoverable error.</summary>
    Failed,
}
