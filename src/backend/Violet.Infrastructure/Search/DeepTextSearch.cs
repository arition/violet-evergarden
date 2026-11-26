using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Pgvector;
using Violet.Infrastructure.Enrichment;
using Violet.Infrastructure.Persistence;
using Violet.Infrastructure.Persistence.Entities;

namespace Violet.Infrastructure.Search;

/// <summary>Ranks items by their closest chunk in the active deep embedding space.</summary>
public sealed class DeepTextSearch(VioletDbContext db, DeepEnrichmentOptions options, DeepEnrichmentIndex index, OpenAiDeepClient client)
{
    /// <summary>Embeds a query only when compatible rows exist, and checks the same generation when reading them.</summary>
    internal async Task<Guid[]> FindAsync(string query, CancellationToken cancellationToken)
    {
        if (options.EmbeddingModelId is not { } modelId || await index.GetSearchGenerationAsync(cancellationToken) is not { } generation)
        {
            return [];
        }
        Vector embedding;
        try
        {
            embedding = (await client.EmbedAsync(options, [query], cancellationToken))[0];
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or JsonException or KeyNotFoundException or
            InvalidDataException or InvalidOperationException or FormatException)
        {
            // The payload and provider response can contain private text. Neither belongs in search logs.
            return [];
        }

        // The CASE guards the distance operator even if the planner reorders filters. The state check and chunk read share one snapshot.
        return await db.Database.SqlQuery<Guid>($"""
            WITH distances AS (
                SELECT e.item_id, CASE WHEN e.dimensions = {options.Dimensions} THEN e.embedding <=> {embedding} END AS distance
                FROM deep_index_state s JOIN text_embeddings e ON e.model_id = s.model_id AND e.dimensions = s.dimensions
                WHERE s.id = {DeepIndexState.SingletonId} AND s.revision = {options.Revision} AND s.signature = {options.Signature}
                    AND s.generation = {generation} AND s.model_id = {modelId} AND s.dimensions = {options.Dimensions}
            )
            SELECT item_id AS "Value" FROM distances WHERE distance < 'NaN'::double precision
            GROUP BY item_id ORDER BY min(distance), item_id LIMIT {HybridSearch.ResultLimit}
            """).ToArrayAsync(cancellationToken);
    }
}
