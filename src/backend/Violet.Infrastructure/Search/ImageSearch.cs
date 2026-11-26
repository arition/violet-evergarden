using Microsoft.EntityFrameworkCore;
using Microsoft.ML.OnnxRuntime;
using Npgsql;
using NpgsqlTypes;
using Pgvector;
using SixLabors.ImageSharp.Formats;
using SixLabors.ImageSharp.Memory;
using Violet.Infrastructure.Enrichment;
using Violet.Infrastructure.Imaging;
using Violet.Infrastructure.Ingestion;
using Violet.Infrastructure.Persistence;
using Violet.Infrastructure.Persistence.Entities;

namespace Violet.Infrastructure.Search;

/// <summary>Finds indexed images using byte identity, perceptual hash, and local SigLIP similarity.</summary>
public sealed class ImageSearch(VioletDbContext db, LocalEnrichmentModels models)
{
    /// <summary>Maximum encoded size of a reverse image query.</summary>
    public const int MaxUploadBytes = 8 * 1024 * 1024;
    private const int MaxQueryPixels = 8_000_000;
    private const int MaxQueryEdge = 8192;
    private const int MaxHammingDistance = 8;
    private const double MaxCosineDistance = 0.5;
    private const int VisualCandidateLimit = 200;
    private const int ResultLimit = 50;
    private static readonly TimeSpan InferenceBudget = TimeSpan.FromSeconds(2);
    private static readonly DecoderOptions QueryDecoder =
        ImageDerivativePipeline.CreateBoundedRasterDecoder(allocationLimitMegabytes: 64, accumulativeLimitMegabytes: 128);

    /// <summary>Looks up the primary asset or an explicitly linked asset without reopening the stored original.</summary>
    public async Task<ImageSearchHit[]?> FindSimilarAsync(Guid itemId, Guid? assetId, WorkspaceFilter filter,
        CancellationToken cancellationToken)
    {
        var querySignals = await (from item in db.Items
                                  join asset in db.Assets on (assetId ?? item.PrimaryAssetId) equals (Guid?)asset.Id
                                  where item.Id == itemId && (item.PrimaryAssetId == asset.Id ||
                                      db.ItemAssets.Any(link => link.ItemId == itemId && link.AssetId == asset.Id))
                                  select new ImageSearchSignals(asset.Sha256, asset.Phash64, asset.LocalSiglipVec))
            .SingleOrDefaultAsync(cancellationToken);
        return querySignals is null ? null : await FindAsync(querySignals, filter, itemId, cancellationToken);
    }

    /// <summary>Reads an ephemeral query from bounded bytes and performs a read-only search.</summary>
    public async Task<ImageSearchHit[]> FindUploadedAsync(byte[] bytes, int length, string? mimeType, WorkspaceFilter filter,
        CancellationToken cancellationToken)
    {
        if (length <= 0 || length > MaxUploadBytes || length > bytes.Length)
        {
            throw new InvalidDataException("The query image must be nonempty and at most 8 MiB.");
        }
        // Telegram photos may arrive without a declared raster type. Web uploads still validate their Content-Type.
        mimeType ??= ImageDerivativePipeline.DetectRasterMimeType(bytes.AsSpan(0, length)) ??
            throw new InvalidDataException("The query image must be JPEG, PNG, WebP, or GIF.");
        var querySignals = await ExtractUploadSignalsAsync(bytes, length, mimeType, cancellationToken);
        return await FindAsync(querySignals, filter, excludedItemId: null, cancellationToken);
    }

    /// <summary>Validates dimensions before allocating pixels and reuses the ingest hash and vision model.</summary>
    private async Task<ImageSearchSignals> ExtractUploadSignalsAsync(byte[] bytes, int length, string mimeType,
        CancellationToken cancellationToken)
    {
        using var source = new MemoryStream(bytes, 0, length, writable: false);
        using var image = await ImageDerivativePipeline.DecodeValidatedFirstFrameAsync(
            source, QueryDecoder, mimeType, MaxQueryPixels, MaxQueryEdge, cancellationToken);
        var sha256 = CaptureInput.ComputeSha256(bytes.AsSpan(0, length));
        var phash64 = ImageDerivativePipeline.CalculatePerceptualHash(image);
        cancellationToken.ThrowIfCancellationRequested();

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(InferenceBudget);
        try
        {
            return new ImageSearchSignals(sha256, phash64, models.TryEncodeImage(image, deadline.Token));
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new ImageSearchSignals(sha256, phash64, null);
        }
        catch (Exception exception) when (exception is OnnxRuntimeException or InvalidDataException or InvalidMemoryOperationException)
        {
            return new ImageSearchSignals(sha256, phash64, null);
        }
    }

    /// <summary>Combines independent duplicate and cosine candidates, then selects one best match per item.</summary>
    private async Task<ImageSearchHit[]> FindAsync(ImageSearchSignals querySignals, WorkspaceFilter filter, Guid? excludedItemId,
        CancellationToken cancellationToken)
    {
        // These settings apply only to this transaction and never leak to pooled connections.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.Database.ExecuteSqlRawAsync("SET LOCAL statement_timeout = '4s'; SET LOCAL hnsw.ef_search = 200", cancellationToken);
        var rows = await db.Database.SqlQueryRaw<ImageSearchRow>("""
            WITH eligible_items AS NOT MATERIALIZED (
                SELECT id, primary_asset_id FROM items
                WHERE id IS DISTINCT FROM @excluded_item_id
                    AND (@tier IS NULL OR tier = @tier)
                    AND (@kind IS NULL OR kind = @kind)
                    AND (NOT @favorites_only OR is_favorite)
            ), nearest_assets AS MATERIALIZED (
                SELECT a.id FROM assets a
                WHERE @embedding IS NOT NULL AND a.local_siglip_vec IS NOT NULL
                    AND (EXISTS (SELECT 1 FROM eligible_items i WHERE i.primary_asset_id = a.id)
                        OR EXISTS (SELECT 1 FROM item_assets ia JOIN eligible_items i ON i.id = ia.item_id WHERE ia.asset_id = a.id))
                ORDER BY a.local_siglip_vec <=> @embedding
                LIMIT @visual_candidate_limit
            ), candidates AS (
                SELECT id FROM assets WHERE sha256 = @sha256
                UNION
                SELECT id FROM assets WHERE bit_count((phash_64 # @phash)::bit(64)) <= @max_hamming_distance
                UNION
                SELECT id FROM nearest_assets
            ), measured AS MATERIALIZED (
                SELECT a.id, a.sha256 = @sha256 AS exact,
                    bit_count((a.phash_64 # @phash)::bit(64))::int AS hamming,
                    a.local_siglip_vec <=> @embedding AS distance
                FROM candidates c JOIN assets a ON a.id = c.id
            ), scored AS (
                SELECT id, hamming, CASE WHEN distance <= 2 THEN distance END AS distance,
                    CASE WHEN exact THEN 0 WHEN hamming <= @max_hamming_distance THEN 1 ELSE 2 END AS match_rank
                FROM measured WHERE exact OR hamming <= @max_hamming_distance OR distance <= @max_cosine_distance
            ), matches AS (
                SELECT i.id AS item_id, s.id AS asset_id, s.hamming, s.distance, s.match_rank
                FROM scored s JOIN eligible_items i ON i.primary_asset_id = s.id
                UNION ALL
                SELECT i.id, s.id, s.hamming, s.distance, s.match_rank
                FROM scored s JOIN item_assets ia ON ia.asset_id = s.id JOIN eligible_items i ON i.id = ia.item_id
            ), best_items AS (
                SELECT DISTINCT ON (item_id) * FROM matches
                ORDER BY item_id, match_rank, CASE WHEN match_rank < 2 THEN hamming END, distance, asset_id
            ), ranked AS MATERIALIZED (
                SELECT * FROM best_items
                ORDER BY match_rank, CASE WHEN match_rank < 2 THEN hamming END, distance, item_id
                LIMIT @result_limit
            )
            SELECT i.id AS "Id", i.kind AS "Kind", i.tier AS "Tier", i.title AS "Title",
                i.canonical_url AS "CanonicalUrl", i.domain AS "Domain",
                CASE WHEN i.kind = 'Webpage' THEN i.id ELSE page.id END AS "SourcePageId",
                CASE WHEN i.kind = 'Webpage' THEN i.canonical_url ELSE i.source_page_url END AS "SourcePageUrl",
                a.id AS "AssetId", a.width AS "Width", a.height AS "Height", a.thumbnail_blob IS NOT NULL AS "HasThumbnail",
                r.match_rank AS "MatchRank", r.hamming AS "HammingDistance", 1 - r.distance AS "CosineSimilarity"
            FROM ranked r JOIN items i ON i.id = r.item_id JOIN assets a ON a.id = r.asset_id
            LEFT JOIN LATERAL (
                SELECT parent.id FROM items parent WHERE parent.kind = 'Webpage' AND parent.canonical_url = i.source_page_url
                ORDER BY parent.captured_at DESC, parent.id LIMIT 1
            ) page ON true
            ORDER BY r.match_rank, CASE WHEN r.match_rank < 2 THEN r.hamming END, r.distance, i.id
            """,
            new NpgsqlParameter<Guid?>("excluded_item_id", NpgsqlDbType.Uuid) { TypedValue = excludedItemId },
            new NpgsqlParameter<string?>("tier", NpgsqlDbType.Text) { TypedValue = filter.Tier?.ToString() },
            new NpgsqlParameter<string?>("kind", NpgsqlDbType.Text) { TypedValue = filter.Kind?.ToString() },
            new NpgsqlParameter<bool>("favorites_only", filter.IsFavoritesOnly),
            new NpgsqlParameter<Vector?>("embedding", querySignals.Embedding) { DataTypeName = "vector" },
            new NpgsqlParameter<string>("sha256", querySignals.Sha256),
            new NpgsqlParameter<long?>("phash", NpgsqlDbType.Bigint) { TypedValue = querySignals.Phash64 },
            new NpgsqlParameter<int>("max_hamming_distance", MaxHammingDistance),
            new NpgsqlParameter<double>("max_cosine_distance", MaxCosineDistance),
            new NpgsqlParameter<int>("visual_candidate_limit", VisualCandidateLimit),
            new NpgsqlParameter<int>("result_limit", ResultLimit)).ToArrayAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return [.. rows.Select(row => new ImageSearchHit(row.Id, row.Kind, row.Tier, row.Title, row.CanonicalUrl, row.Domain,
            row.SourcePageId, row.SourcePageUrl, new SearchPreview(row.AssetId, row.Width, row.Height, row.HasThumbnail),
            row.MatchRank switch { 0 => "Exact", 1 => "NearDuplicate", _ => "Visual" }, row.HammingDistance, row.CosineSimilarity))];
    }

    /// <summary>The stored or transient features in the library's hash and vector spaces.</summary>
    private sealed record ImageSearchSignals(string Sha256, long? Phash64, Vector? Embedding);

    /// <summary>One ranked item and its selected asset before the preview is shaped for the API.</summary>
    private sealed record ImageSearchRow(Guid Id, string Kind, string Tier, string? Title, string? CanonicalUrl, string? Domain,
        Guid? SourcePageId, string? SourcePageUrl, Guid AssetId, int Width, int Height, bool HasThumbnail,
        int MatchRank, int? HammingDistance, double? CosineSimilarity);
}

/// <summary>A ranked capture, its matching preview and source, and the measurements available for the match.</summary>
public sealed record ImageSearchHit(Guid Id, string Kind, string Tier, string? Title, string? CanonicalUrl, string? Domain,
    Guid? SourcePageId, string? SourcePageUrl, SearchPreview Preview, string MatchKind, int? HammingDistance, double? CosineSimilarity);
