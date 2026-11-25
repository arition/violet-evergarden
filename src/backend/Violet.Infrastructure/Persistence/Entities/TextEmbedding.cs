using Pgvector;

namespace Violet.Infrastructure.Persistence.Entities;

/// <summary>A text chunk embedding identified by the model that produced it.</summary>
public sealed class TextEmbedding
{
    /// <summary>Primary key for the chunk embedding row.</summary>
    public Guid Id { get; init; }

    /// <summary>Captured item whose text or caption produced this chunk.</summary>
    public Guid ItemId { get; init; }

    /// <summary>Zero-based position of the chunk within the item for a given model.</summary>
    public int ChunkIndex { get; init; }

    /// <summary>Configured embedding model identifier so vectors from different models never mix.</summary>
    public required string ModelId { get; init; }

    /// <summary>Vector length matching <c>vector_dims(embedding)</c>.</summary>
    public int Dimensions { get; set; }

    /// <summary>Variable-dimension embedding vector produced by <see cref="ModelId" />.</summary>
    public required Vector Embedding { get; set; }
}
