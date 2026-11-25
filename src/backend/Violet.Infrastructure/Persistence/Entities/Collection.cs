namespace Violet.Infrastructure.Persistence.Entities;

/// <summary>An owner-defined group of items.</summary>
public sealed class Collection
{
    /// <summary>Primary key for the collection.</summary>
    public Guid Id { get; init; }

    /// <summary>Non-blank display name chosen by the owner.</summary>
    public required string Name { get; set; }

    /// <summary>UTC timestamp when the collection was created.</summary>
    public DateTimeOffset CreatedAt { get; init; }
}
