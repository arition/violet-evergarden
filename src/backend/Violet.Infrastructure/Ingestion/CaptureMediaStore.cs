using Microsoft.EntityFrameworkCore;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats;
using Violet.Infrastructure.BlobStorage;
using Violet.Infrastructure.Imaging;
using Violet.Infrastructure.Persistence;
using Violet.Infrastructure.Persistence.Entities;

namespace Violet.Infrastructure.Ingestion;

/// <summary>Validates media and attaches only files covered by the capture's blob reference locks.</summary>
public sealed class CaptureMediaStore(VioletDbContext db, BlobReferenceStore references, ContentAddressedBlobStore blobs,
    ImageDerivativePipeline imaging)
{
    private const long MaxImagePixels = 32_000_000;
    private static readonly DecoderOptions FirstFrameOptions = new() { MaxFrames = 1 };

    /// <summary>Checks if each digest names a reusable image asset. This is a hint, not a reservation.</summary>
    internal async Task<PreflightImage[]> PreflightAsync(string[] hashes, CancellationToken cancellationToken)
    {
        var assets = await FindAssetsAsync(hashes, cancellationToken);
        var results = new PreflightImage[hashes.Length];
        for (var i = 0; i < hashes.Length; i++)
        {
            var hash = hashes[i];
            results[i] = new PreflightImage(hash,
                assets.TryGetValue(hash, out var asset) && await VerifyAssetAsync(asset, cancellationToken));
        }
        return results;
    }

    /// <summary>Checks that a previously validated screenshot is still available under its recorded digest.</summary>
    internal async Task<bool> HasStoredVisualAsync(string? digest, CancellationToken cancellationToken)
    {
        if (digest is null)
        {
            return false;
        }
        try
        {
            await blobs.VerifyAsync(digest, cancellationToken: cancellationToken);
            return true;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException or InvalidDataException)
        {
            return false;
        }
    }

    /// <summary>Validates a PNG or WebP screenshot before archiving its original bytes.</summary>
    internal static async Task<SnapshotUpload> PrepareVisualSnapshotAsync(byte[] bytes, CancellationToken cancellationToken)
    {
        CaptureInput.ValidateImageSize(bytes);
        using var source = new MemoryStream(bytes, writable: false);
        try
        {
            var imageInfo = await IdentifyImageAsync(source, cancellationToken);
            if (imageInfo.Metadata.DecodedImageFormat?.DefaultMimeType is not ("image/png" or "image/webp"))
            {
                throw new CaptureRejectedException("visualSnapshot must be a PNG or WebP image.");
            }
            using var decoded = await Image.LoadAsync(FirstFrameOptions, source, cancellationToken);
        }
        catch (Exception exception) when (IsImageDecodeError(exception))
        {
            throw new CaptureRejectedException("visualSnapshot is not a decodable image.");
        }
        return new SnapshotUpload(bytes, BlobEncoding.Raw);
    }

    /// <summary>Prepares all digests, locks them as one batch, and resolves the saved asset IDs.</summary>
    internal async Task<Dictionary<string, Guid>> AttachAsync(IEnumerable<CaptureImage> images,
        SnapshotUpload? html, SnapshotUpload? visual, CancellationToken cancellationToken)
    {
        var uploadsBySha256 = images.GroupBy(image => image.Sha256)
            .ToDictionary(group => group.Key, group => group.Select(image => image.Bytes).FirstOrDefault(bytes => bytes is not null));
        var hashes = uploadsBySha256.Keys.ToArray();
        var existingBySha256 = await FindAssetsAsync(hashes, cancellationToken);
        var preparedBySha256 = new Dictionary<string, PreparedImage>();
        foreach (var (hash, bytes) in uploadsBySha256)
        {
            if (bytes is not null && !existingBySha256.ContainsKey(hash))
            {
                preparedBySha256.Add(hash, await PrepareImageAsync(bytes, cancellationToken));
            }
        }

        var lockedDigests = hashes.ToHashSet();
        lockedDigests.UnionWith(existingBySha256.Values.Select(asset => asset.ThumbnailBlob).OfType<string>());
        lockedDigests.UnionWith(preparedBySha256.Values.Select(image => image.ThumbnailSha256));
        if (html is not null)
        {
            lockedDigests.Add(html.Sha256);
        }
        if (visual is not null)
        {
            lockedDigests.Add(visual.Sha256);
        }
        await references.LockReferencesAsync(lockedDigests, cancellationToken);

        // READ COMMITTED must see any writer we waited for. We can only use a preview we already locked.
        var currentBySha256 = await FindAssetsAsync(hashes, cancellationToken);
        var assetIdsBySha256 = new Dictionary<string, Guid>(hashes.Length);
        foreach (var hash in hashes)
        {
            if (currentBySha256.TryGetValue(hash, out var asset))
            {
                if (asset.ThumbnailBlob is { } thumbnail && !lockedDigests.Contains(thumbnail))
                {
                    throw new CaptureRejectedException("An image changed during capture. Run preflight and try again.", isConflict: true);
                }
                if (!await VerifyAssetAsync(asset, cancellationToken))
                {
                    throw new CaptureRejectedException("A stored image or preview is missing or corrupt.", isConflict: true);
                }
                assetIdsBySha256.Add(hash, asset.Id);
            }
            else if (!preparedBySha256.ContainsKey(hash))
            {
                if (uploadsBySha256[hash] is not { } bytes)
                {
                    throw new CaptureRejectedException("An image reference is unavailable. Try again with its bytes.", isConflict: true);
                }
                // The last reference was reaped while we waited. Reuse the locks if they cover the regenerated preview.
                var upload = await PrepareImageAsync(bytes, cancellationToken);
                if (!lockedDigests.Contains(upload.ThumbnailSha256))
                {
                    throw new CaptureRejectedException("An image changed during capture. Run preflight and try again.", isConflict: true);
                }
                preparedBySha256.Add(hash, upload);
            }
        }

        foreach (var (hash, upload) in preparedBySha256)
        {
            if (!assetIdsBySha256.ContainsKey(hash))
            {
                assetIdsBySha256.Add(hash, await WriteImageAsync(hash, upload, cancellationToken));
            }
        }
        foreach (var snapshot in new[] { html, visual }.OfType<SnapshotUpload>())
        {
            using var content = new MemoryStream(snapshot.Bytes, writable: false);
            await blobs.WriteAsync(content, snapshot.Encoding, snapshot.Sha256, cancellationToken);
        }
        return assetIdsBySha256;
    }

    /// <summary>Loads just the blob fingerprints and row IDs needed to reuse images.</summary>
    private Task<Dictionary<string, StoredImage>> FindAssetsAsync(string[] hashes, CancellationToken cancellationToken) =>
        hashes.Length == 0 ? Task.FromResult(new Dictionary<string, StoredImage>()) :
        db.Assets.Where(asset => hashes.Contains(asset.Sha256))
            .Select(asset => new StoredImage(asset.Id, asset.Sha256, asset.ThumbnailBlob))
            .ToDictionaryAsync(asset => asset.Sha256, cancellationToken);

    /// <summary>Verifies the original and any preview before reporting or attaching a stored image.</summary>
    private async Task<bool> VerifyAssetAsync(StoredImage asset, CancellationToken cancellationToken)
    {
        try
        {
            await blobs.VerifyAsync(asset.Sha256, cancellationToken: cancellationToken);
            if (asset.ThumbnailBlob is { } thumbnail)
            {
                await blobs.VerifyAsync(thumbnail, cancellationToken: cancellationToken);
            }
            return true;
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException or InvalidDataException)
        {
            return false;
        }
    }

    /// <summary>Validates a new image and computes its derivative digest before taking the blob locks.</summary>
    private async Task<PreparedImage> PrepareImageAsync(byte[] bytes, CancellationToken cancellationToken)
    {
        using var source = new MemoryStream(bytes, writable: false);
        try
        {
            await IdentifyImageAsync(source, cancellationToken);
            var derivatives = await imaging.CreateAsync(source, cancellationToken: cancellationToken);
            return new PreparedImage(bytes, derivatives, CaptureInput.ComputeSha256(derivatives.ThumbnailWebp));
        }
        catch (Exception exception) when (IsImageDecodeError(exception))
        {
            throw new CaptureRejectedException("The uploaded bytes are not a decodable image.");
        }
    }

    /// <summary>Checks the declared pixel count before a decoder allocates space for pixels.</summary>
    private static async Task<ImageInfo> IdentifyImageAsync(Stream source, CancellationToken cancellationToken)
    {
        var info = await Image.IdentifyAsync(FirstFrameOptions, source, cancellationToken);
        if (info.Width <= 0 || info.Height <= 0 || (long)info.Width * info.Height > MaxImagePixels)
        {
            throw new CaptureRejectedException($"An image must contain at most {MaxImagePixels:N0} pixels.");
        }
        source.Position = 0;
        return info;
    }

    /// <summary>Distinguishes a rejected image from cancellation or an infrastructure failure.</summary>
    private static bool IsImageDecodeError(Exception exception) => exception is UnknownImageFormatException or InvalidImageContentException
        or InvalidDataException or EndOfStreamException or NotSupportedException;

    /// <summary>Writes the validated original and WebP preview under their expected digests.</summary>
    private async Task<Guid> WriteImageAsync(string sha256, PreparedImage upload, CancellationToken cancellationToken)
    {
        using var source = new MemoryStream(upload.Bytes, writable: false);
        using var thumbnail = new MemoryStream(upload.Derivatives.ThumbnailWebp, writable: false);
        await blobs.WriteAsync(source, expectedSha256: sha256, cancellationToken: cancellationToken);
        await blobs.WriteAsync(thumbnail, expectedSha256: upload.ThumbnailSha256, cancellationToken: cancellationToken);
        var asset = new Asset
        {
            Id = Guid.NewGuid(),
            Sha256 = sha256,
            MimeType = upload.Derivatives.MimeType,
            Width = upload.Derivatives.Width,
            Height = upload.Derivatives.Height,
            ByteSize = upload.Bytes.Length,
            ThumbnailBlob = upload.ThumbnailSha256,
            Phash64 = upload.Derivatives.Phash64,
        };
        db.Assets.Add(asset);
        return asset.Id;
    }

    /// <summary>Reusable asset metadata needed for the blob lock and verification.</summary>
    private sealed record StoredImage(Guid Id, string Sha256, string? ThumbnailBlob);

    /// <summary>A decoded original and its derivative, ready for publication under a digest lock.</summary>
    private sealed record PreparedImage(byte[] Bytes, ImageDerivatives Derivatives, string ThumbnailSha256);
}

/// <summary>Validated client snapshot with a digest of the bytes before any storage encoding.</summary>
internal sealed record SnapshotUpload(byte[] Bytes, BlobEncoding Encoding)
{
    /// <summary>Digest used for locking, writing, and referencing the snapshot.</summary>
    internal string Sha256 { get; } = CaptureInput.ComputeSha256(Bytes);
}
