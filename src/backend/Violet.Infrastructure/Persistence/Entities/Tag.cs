namespace Violet.Infrastructure.Persistence.Entities;

/// <summary>A reusable tag name. Its provenance is recorded on each assignment.</summary>
public sealed class Tag
{
    /// <summary>Primary key for the tag.</summary>
    public Guid Id { get; init; }

    /// <summary>Unique non-blank tag label.</summary>
    public required string Name { get; set; }
}
