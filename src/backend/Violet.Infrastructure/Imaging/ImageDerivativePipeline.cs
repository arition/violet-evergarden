namespace Violet.Infrastructure.Imaging;

/// <summary>An image's detected MIME type, orientation-adjusted dimensions, WebP preview bytes, and signed 64-bit pHash.</summary>
public sealed record ImageDerivatives(string MimeType, int Width, int Height, byte[] ThumbnailWebp, long Phash64);

/// <summary>Generates an orientation-corrected still preview and a DCT perceptual hash from the first frame.</summary>
public sealed class ImageDerivativePipeline
{
    /// <summary>Default maximum width or height in pixels for generated WebP thumbnails.</summary>
    public const int DefaultMaxThumbnailEdge = 320;

    private const int HashSize = 32;
    private const int LowFrequencySize = 8;
    private const int ThumbnailQuality = 80;
    private static readonly double[,] DctBasis = CreateDctBasis();

    /// <summary>Reads an image from its current stream position and makes a WebP thumbnail without upscaling.</summary>
    public async Task<ImageDerivatives> CreateAsync(
        Stream source,
        int maxThumbnailEdge = DefaultMaxThumbnailEdge,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxThumbnailEdge);
        return Create(await ReadAllAsync(source, cancellationToken), maxThumbnailEdge, cancellationToken);
    }

    /// <summary>Decodes validated image bytes, builds a WebP thumbnail without upscaling, and computes the perceptual hash.</summary>
    internal static ImageDerivatives Create(
        byte[] bytes,
        int maxThumbnailEdge = DefaultMaxThumbnailEdge,
        CancellationToken cancellationToken = default,
        string? mimeType = null)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxThumbnailEdge);
        var detectedMimeType = mimeType ?? RasterCodec.Identify(bytes).MimeType;
        var image = RasterCodec.Decode(bytes, detectedMimeType);
        cancellationToken.ThrowIfCancellationRequested();
        var phash64 = CalculatePerceptualHash(image);
        var preview = image.Width > maxThumbnailEdge || image.Height > maxThumbnailEdge
            ? image.ResizeToFit(maxThumbnailEdge, ResamplingKernel.Lanczos3) : image;
        cancellationToken.ThrowIfCancellationRequested();
        return new ImageDerivatives(detectedMimeType, image.Width, image.Height, RasterCodec.EncodeWebp(preview, ThumbnailQuality), phash64);
    }

    /// <summary>Computes the same hash as the derivative pipeline without building a thumbnail.</summary>
    public async Task<long> ComputePerceptualHashAsync(Stream source, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        var bytes = await ReadAllAsync(source, cancellationToken);
        var image = RasterCodec.Decode(bytes);
        cancellationToken.ThrowIfCancellationRequested();
        return CalculatePerceptualHash(image);
    }

    /// <summary>
    /// Validates the format and dimensions against caller limits before decoding, then returns the first, orientation-corrected
    /// frame. Throws <see cref="InvalidDataException"/> for a mismatched, oversized, or undecodable image.
    /// </summary>
    internal static RgbaImage DecodeValidatedFirstFrame(byte[] bytes, string expectedMimeType, int maxPixels, int maxEdge)
    {
        var info = RasterCodec.Identify(bytes);
        if (!string.Equals(info.MimeType, expectedMimeType, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("The query image does not match its Content-Type.");
        }
        if (info.Width <= 0 || info.Height <= 0 || info.Width > maxEdge || info.Height > maxEdge || (long)info.Width * info.Height > maxPixels)
        {
            throw new InvalidDataException($"The query image may have at most {maxPixels:N0} pixels and {maxEdge} pixels per edge.");
        }
        return RasterCodec.Decode(bytes, info.MimeType);
    }

    /// <summary>Copies the rest of a stream, leaving the caller's stream open.</summary>
    private static async Task<byte[]> ReadAllAsync(Stream source, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        await source.CopyToAsync(buffer, cancellationToken);
        return buffer.ToArray();
    }

    /// <summary>Thresholds a 32 by 32 luminance sample of the orientation-corrected first frame into 64 bits.</summary>
    internal static long CalculatePerceptualHash(RgbaImage image)
    {
        var sample = image.Resize(HashSize, HashSize, ResamplingKernel.Bicubic).Pixels;
        var rows = new double[HashSize, LowFrequencySize];
        // The transform is separable. Keep just eight horizontal frequencies per row, then transform the columns.
        for (var y = 0; y < HashSize; y++)
        {
            for (var x = 0; x < HashSize; x++)
            {
                var offset = 4 * (y * HashSize + x);
                var luminance = 0.299 * sample[offset] + 0.587 * sample[offset + 1] + 0.114 * sample[offset + 2];
                // Composite onto white so invisible RGB values do not affect the hash.
                luminance = 255 - (255 - luminance) * sample[offset + 3] / 255;
                for (var u = 0; u < LowFrequencySize; u++)
                {
                    rows[y, u] += luminance * DctBasis[u, x];
                }
            }
        }

        Span<double> coefficients = stackalloc double[LowFrequencySize * LowFrequencySize];
        coefficients.Clear();
        for (var v = 0; v < LowFrequencySize; v++)
        {
            for (var u = 0; u < LowFrequencySize; u++)
            {
                for (var y = 0; y < HashSize; y++)
                {
                    coefficients[v * LowFrequencySize + u] += rows[y, u] * DctBasis[v, y];
                }
            }
        }

        // Exclude the average brightness (DC) from the median. The tolerance keeps roundoff noise out of tied bits.
        Span<double> acCoefficients = stackalloc double[coefficients.Length - 1];
        coefficients[1..].CopyTo(acCoefficients);
        acCoefficients.Sort();
        var cutoff = acCoefficients[acCoefficients.Length / 2] + 1e-9;
        ulong hash = 0;
        foreach (var coefficient in coefficients)
        {
            hash = (hash << 1) | (coefficient > cutoff ? 1UL : 0UL);
        }

        return unchecked((long)hash);
    }

    /// <summary>Precomputes cosine weights for the retained DCT frequencies.</summary>
    private static double[,] CreateDctBasis()
    {
        var basis = new double[LowFrequencySize, HashSize];
        for (var frequency = 0; frequency < LowFrequencySize; frequency++)
        {
            var weight = frequency == 0 ? Math.Sqrt(0.5) : 1;
            for (var coordinate = 0; coordinate < HashSize; coordinate++)
            {
                basis[frequency, coordinate] = weight * Math.Cos(Math.PI * (coordinate + 0.5) * frequency / HashSize);
            }
        }

        return basis;
    }
}
