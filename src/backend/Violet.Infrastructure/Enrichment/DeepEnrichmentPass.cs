using System.Text;
using Microsoft.EntityFrameworkCore;
using Pgvector;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Processing;
using Violet.Infrastructure.BlobStorage;
using Violet.Infrastructure.Curation;
using Violet.Infrastructure.Imaging;
using Violet.Infrastructure.Ingestion;
using Violet.Infrastructure.Persistence;
using Violet.Infrastructure.Persistence.Entities;

namespace Violet.Infrastructure.Enrichment;

/// <summary>Prepares vision descriptions and text embeddings for Vault items and commits them through the queue fence.</summary>
public sealed class DeepEnrichmentPass(VioletDbContext db, ContentAddressedBlobStore? blobs, DeepEnrichmentOptions options,
    DeepEnrichmentIndex index, OpenAiDeepClient client) : IEnrichmentPassHandler
{
    private const int VisionImageEdge = 1024;
    private const int MaxVisionImageBytes = 2 * 1024 * 1024;
    private const int ChunkBytes = 2000;
    private const int MaxMarkdownChunks = 16;
    private const int MaxCaptionChunks = 6;
    private DeepOutput? output;

    /// <inheritdoc />
    public bool IsReady() => options.IsOwnerManaged || options.Revision != 0 && (options.Vision is null || blobs is not null);

    /// <inheritdoc />
    /// <remarks>Owner-managed settings activate their revision when the owner saves them, so only deployment settings reconcile here.</remarks>
    public Task ReconcileAsync(CancellationToken cancellationToken) =>
        options.IsOwnerManaged ? Task.CompletedTask : index.ReconcileAsync(cancellationToken);

    /// <inheritdoc />
    /// <remarks>An owner can turn vision on in a deployment without a blob root; those jobs then wait instead of failing.</remarks>
    public Task<long?> GetClaimGenerationAsync(CancellationToken cancellationToken) => options.Vision is not null && blobs is null
        ? Task.FromResult<long?>(null) : index.GetCurrentGenerationAsync(cancellationToken);

    /// <inheritdoc />
    public bool CanClaim(long? generation) => generation is not null;

    /// <inheritdoc />
    public async Task StageOutputAsync(Guid targetId, CancellationToken cancellationToken) =>
        await StageOutputAsync(targetId, await GetClaimGenerationAsync(cancellationToken), cancellationToken);

    /// <inheritdoc />
    public Task StageOutputAsync(Guid targetId, long? generation, CancellationToken cancellationToken) =>
        generation is { } activeGeneration ? StageOutputAsync(targetId, activeGeneration, cancellationToken) : Task.CompletedTask;

    /// <summary>Reads eligible inputs and prepares bounded output before opening a write transaction.</summary>
    public async Task StageOutputAsync(Guid targetId, long generation, CancellationToken cancellationToken)
    {
        var input = await db.Items.Where(item => item.Id == targetId && item.Tier == StorageTier.Vault)
            .Select(item => new DeepInput(item.Id, item.PrimaryAssetId, item.ReadableMarkdown)).SingleOrDefaultAsync(cancellationToken);
        if (input is null)
        {
            return;
        }
        var asset = input.PrimaryAssetId is { } assetId
            ? await db.Assets.Where(row => row.Id == assetId).Select(row => new VisionAsset(row.Id, row.Sha256, row.Width, row.Height,
                row.ByteSize, row.VlmCaption, row.VlmModelId, row.VlmTags)).SingleOrDefaultAsync(cancellationToken)
            : null;
        VisionDescription? generated = null;
        if (options.Vision is not null && asset is not null && (asset.ModelId != options.VisionModelId || asset.Caption is null || asset.Tags is null))
        {
            var jpeg = await PrepareImageAsync(asset, cancellationToken);
            if (await index.GetCurrentGenerationAsync(cancellationToken) != generation)
            {
                return;
            }
            generated = await client.DescribeAsync(options, jpeg, cancellationToken);
        }

        Vector[] vectors = [];
        if (options.Embeddings is not null)
        {
            var chunks = new List<string>();
            ChunkText(input.Markdown, MaxMarkdownChunks, chunks);
            ChunkText(generated?.Description ?? asset?.Caption, MaxCaptionChunks, chunks);
            if (chunks.Count != 0)
            {
                if (await index.GetCurrentGenerationAsync(cancellationToken) != generation)
                {
                    return;
                }
                vectors = await client.EmbedAsync(options, [.. chunks], cancellationToken);
            }
        }
        output = new DeepOutput(input, asset, generated, vectors);
    }

    /// <inheritdoc />
    public Task<bool> PersistOutputAsync(long? generation, CancellationToken cancellationToken) =>
        generation is { } activeGeneration ? PersistOutputAsync(activeGeneration, cancellationToken) : Task.FromResult(false);

    /// <summary>Writes the prepared result while the active generation is locked, inside the queue completion transaction.</summary>
    public async Task<bool> PersistOutputAsync(long generation, CancellationToken cancellationToken)
    {
        if (db.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException("Deep output requires the queue completion transaction.");
        }
        if (output is not { } result || !await index.LockGenerationAsync(generation, cancellationToken))
        {
            return false;
        }
        var item = await ItemWriteLocks.FindAsync(db, result.Input.ItemId, cancellationToken);
        if (item is null || item.Tier != StorageTier.Vault)
        {
            return false;
        }
        if (item.PrimaryAssetId != result.Input.PrimaryAssetId || item.ReadableMarkdown != result.Input.Markdown)
        {
            throw new InvalidOperationException("Deep Enrichment inputs changed during the attempt.");
        }
        if (options.VisionModelId is { } visionModelId && result.Asset is { } visionAsset)
        {
            await PersistVisionAsync(item, visionModelId, visionAsset, result.Generated, cancellationToken);
        }
        if (options.EmbeddingModelId is { } embeddingModelId)
        {
            await db.TextEmbeddings.Where(row => row.ItemId == item.Id).ExecuteDeleteAsync(cancellationToken);
            for (var position = 0; position < result.Vectors.Length; position++)
            {
                db.TextEmbeddings.Add(new TextEmbedding
                {
                    Id = Guid.NewGuid(),
                    ItemId = item.Id,
                    ChunkIndex = position,
                    ModelId = embeddingModelId,
                    Dimensions = options.Dimensions,
                    Embedding = result.Vectors[position],
                });
            }
        }
        return true;
    }

    /// <summary>Shares the description by asset and offers its tags once per item and vision input.</summary>
    private async Task PersistVisionAsync(Item item, string modelId, VisionAsset preparedAsset, VisionDescription? generated,
        CancellationToken cancellationToken)
    {
        var tags = preparedAsset.Tags;
        if (generated is not null)
        {
            var asset = (await db.Assets.FromSql($"SELECT * FROM assets WHERE id = {preparedAsset.Id} FOR UPDATE")
                .ToArrayAsync(cancellationToken)).Single();
            if (asset.VlmModelId == modelId && asset.VlmCaption is not null && asset.VlmTags is not null)
            {
                // Another Vault item may have committed a caption for this asset while this attempt was calling the provider.
                if (options.Embeddings is not null && asset.VlmCaption != generated.Description)
                {
                    throw new InvalidOperationException("The shared vision description changed during the attempt.");
                }
                tags = asset.VlmTags;
            }
            else
            {
                asset.VlmModelId = modelId;
                asset.VlmCaption = generated.Description;
                asset.VlmTags = tags = generated.Tags;
            }
        }
        var input = $"{preparedAsset.Id:N}:{modelId}";
        if (tags is null || item.DeepVisionInput == input)
        {
            return;
        }
        foreach (var tag in tags)
        {
            var tagId = await TagNames.GetOrAddAsync(db, tag, cancellationToken);
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO item_tags (item_id, tag_id, source) VALUES ({item.Id}, {tagId}, 'ai') ON CONFLICT DO NOTHING
                """, cancellationToken);
        }
        item.DeepVisionInput = input;
    }

    /// <summary>Verifies the original and exports only bounded, orientation-corrected first-frame pixels, without metadata.</summary>
    private async Task<byte[]> PrepareImageAsync(VisionAsset asset, CancellationToken cancellationToken)
    {
        using var original = new MemoryStream();
        await (blobs ?? throw new InvalidOperationException("Vision enrichment requires a blob store."))
            .CopyToAsync(asset.Sha256, original, BlobEncoding.Raw, CaptureInput.MaxImageBytes, cancellationToken);
        if (original.Length != asset.ByteSize)
        {
            throw new InvalidDataException("Stored image length does not match the asset.");
        }
        original.Position = 0;
        Size? targetSize = Math.Max(asset.Width, asset.Height) > VisionImageEdge ? new Size(VisionImageEdge, VisionImageEdge) : null;
        using var image = await ImageDerivativePipeline.LoadFirstFrameAsync(original, cancellationToken, targetSize);
        image.Mutate(operation => operation.AutoOrient().BackgroundColor(Color.White));
        if (Math.Max(image.Width, image.Height) > VisionImageEdge)
        {
            image.Mutate(operation => operation.Resize(new ResizeOptions { Size = new Size(VisionImageEdge), Mode = ResizeMode.Max }));
        }
        using var jpeg = new MemoryStream();
        await image.SaveAsync(jpeg, new JpegEncoder { Quality = 85, SkipMetadata = true }, cancellationToken);
        if (jpeg.Length > MaxVisionImageBytes)
        {
            throw new InvalidDataException("Vision input exceeded the image size limit.");
        }
        return jpeg.ToArray();
    }

    /// <summary>Splits at UTF-8 byte and rune boundaries, preferring a nearby word or line break.</summary>
    private static void ChunkText(string? text, int limit, List<string> chunks)
    {
        var remaining = text.AsSpan().Trim();
        for (var index = 0; index < limit && !remaining.IsEmpty; index++)
        {
            var chars = 0;
            var bytes = 0;
            var breakAt = 0;
            foreach (var rune in remaining.EnumerateRunes())
            {
                if (bytes + rune.Utf8SequenceLength > ChunkBytes)
                {
                    break;
                }
                bytes += rune.Utf8SequenceLength;
                chars += rune.Utf16SequenceLength;
                if (bytes >= ChunkBytes * 3 / 4 && Rune.IsWhiteSpace(rune))
                {
                    breakAt = chars;
                }
            }
            var take = chars < remaining.Length && breakAt != 0 ? breakAt : chars;
            chunks.Add(remaining[..take].TrimEnd().ToString());
            remaining = remaining[take..].TrimStart();
        }
    }

    /// <summary>The Vault fields whose capture-time value determines this attempt's output.</summary>
    private sealed record DeepInput(Guid ItemId, Guid? PrimaryAssetId, string? Markdown);

    /// <summary>The verified blob reference and any saved vision result, without the asset's local vector.</summary>
    private sealed record VisionAsset(Guid Id, string Sha256, int Width, int Height, long ByteSize, string? Caption, string? ModelId, string[]? Tags);

    /// <summary>Prepared output held in memory until the worker can complete the claim.</summary>
    private sealed record DeepOutput(DeepInput Input, VisionAsset? Asset, VisionDescription? Generated, Vector[] Vectors);
}
