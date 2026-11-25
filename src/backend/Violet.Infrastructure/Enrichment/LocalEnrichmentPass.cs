using Microsoft.EntityFrameworkCore;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Processing;
using Violet.Infrastructure.BlobStorage;
using Violet.Infrastructure.Imaging;
using Violet.Infrastructure.Ingestion;
using Violet.Infrastructure.Persistence;

namespace Violet.Infrastructure.Enrichment;

/// <summary>Stages OCR and the paired vision embedding on the shared asset that owns the original.</summary>
public sealed class LocalEnrichmentPass(VioletDbContext db, ContentAddressedBlobStore? blobs, LocalEnrichmentModels models)
    : IEnrichmentPassHandler
{
    /// <inheritdoc />
    public bool IsReady() => blobs is not null && models.IsReady;

    /// <inheritdoc />
    public async Task StageOutputAsync(Guid targetId, CancellationToken cancellationToken)
    {
        var asset = await db.Assets.SingleOrDefaultAsync(row => row.Id == targetId, cancellationToken);
        if (asset is null)
        {
            // Retention can delete the asset and cascade to the job after the claim.
            return;
        }

        using var bytes = new MemoryStream();
        await (blobs ?? throw new InvalidOperationException("Local enrichment requires a configured blob store."))
            .CopyToAsync(asset.Sha256, bytes, BlobEncoding.Raw, CaptureInput.MaxImageBytes, cancellationToken);
        if (bytes.Length != asset.ByteSize)
        {
            throw new InvalidDataException("Stored image length does not match the asset.");
        }
        bytes.Position = 0;
        // Ingest already verified the original dimensions and bounded the total decoded pixels.
        Size? targetSize = Math.Max(asset.Width, asset.Height) > RapidOcr.MaxImageEdge
            ? new Size(RapidOcr.MaxImageEdge, RapidOcr.MaxImageEdge) : null;
        using var image = await ImageDerivativePipeline.LoadFirstFrameAsync(bytes, cancellationToken, targetSize);
        image.Mutate(operation => operation.AutoOrient());
        var enriched = await models.EnrichAsync(image, cancellationToken);
        asset.OcrText = enriched.OcrText;
        asset.LocalSiglipVec = enriched.Embedding;
    }
}
