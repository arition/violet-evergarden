using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats;
using SixLabors.ImageSharp.Formats.Gif;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.Formats.Webp;
using SixLabors.ImageSharp.Memory;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;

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
    private static readonly double[,] DctBasis = CreateDctBasis();
    private static readonly DecoderOptions RasterFormats = new()
    {
        Configuration = new Configuration(new JpegConfigurationModule(), new PngConfigurationModule(),
            new WebpConfigurationModule(), new GifConfigurationModule()),
    };
    private static readonly WebpEncoder ThumbnailEncoder = new()
    {
        FileFormat = WebpFileFormatType.Lossy,
        Quality = 80,
        SkipMetadata = true,
    };

    /// <summary>Reads an image from its current stream position and makes a WebP thumbnail without upscaling.</summary>
    public async Task<ImageDerivatives> CreateAsync(
        Stream source,
        int maxThumbnailEdge = DefaultMaxThumbnailEdge,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxThumbnailEdge);
        using var image = await LoadFirstFrameAsync(source, cancellationToken);
        var mimeType = image.Metadata.DecodedImageFormat!.DefaultMimeType;
        image.Mutate(operation => operation.AutoOrient());
        var width = image.Width;
        var height = image.Height;
        var phash64 = CalculatePerceptualHash(image);

        if (width > maxThumbnailEdge || height > maxThumbnailEdge)
        {
            image.Mutate(operation => operation.Resize(new ResizeOptions
            {
                Size = new Size(maxThumbnailEdge, maxThumbnailEdge),
                Mode = ResizeMode.Max,
                Sampler = KnownResamplers.Lanczos3,
            }));
        }

        using var thumbnail = new MemoryStream();
        await image.SaveAsync(thumbnail, ThumbnailEncoder, cancellationToken);
        return new ImageDerivatives(mimeType, width, height, thumbnail.ToArray(), phash64);
    }

    /// <summary>Computes the same hash as the derivative pipeline without building a thumbnail.</summary>
    public async Task<long> ComputePerceptualHashAsync(Stream source, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        using var image = await LoadFirstFrameAsync(source, cancellationToken);
        image.Mutate(operation => operation.AutoOrient());
        cancellationToken.ThrowIfCancellationRequested();
        return CalculatePerceptualHash(image);
    }

    /// <summary>Recognizes JPEG, PNG, WebP, and GIF signatures without decoding pixels; returns null for anything else.</summary>
    internal static string? DetectRasterMimeType(ReadOnlySpan<byte> bytes)
    {
        try
        {
            return Image.DetectFormat(RasterFormats, bytes).DefaultMimeType;
        }
        catch (Exception exception) when (exception is UnknownImageFormatException or NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>Decodes only the first frame and leaves the caller's stream open.</summary>
    internal static Task<Image<Rgba32>> LoadFirstFrameAsync(Stream source, CancellationToken cancellationToken, Size? targetSize = null) =>
        Image.LoadAsync<Rgba32>(new DecoderOptions { MaxFrames = 1, TargetSize = targetSize }, source, cancellationToken);

    /// <summary>Validates dimensions against caller limits and decodes only the first, orientation-corrected frame.</summary>
    internal static async Task<Image<Rgba32>> DecodeValidatedFirstFrameAsync(Stream source, DecoderOptions decoder, string expectedMimeType,
        int maxPixels, int maxEdge, CancellationToken cancellationToken)
    {
        Image<Rgba32>? image = null;
        try
        {
            var info = await Image.IdentifyAsync(decoder, source, cancellationToken);
            if (!string.Equals(info.Metadata.DecodedImageFormat?.DefaultMimeType, expectedMimeType, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("The query image does not match its Content-Type.");
            }
            if (info.Width <= 0 || info.Height <= 0 || info.Width > maxEdge || info.Height > maxEdge ||
                (long)info.Width * info.Height > maxPixels)
            {
                throw new InvalidDataException($"The query image may have at most {maxPixels:N0} pixels and {maxEdge} pixels per edge.");
            }
            source.Position = 0;
            image = await Image.LoadAsync<Rgba32>(decoder, source, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            image.Mutate(operation => operation.AutoOrient());
            var oriented = image;
            image = null;
            return oriented;
        }
        catch (Exception exception) when (exception is UnknownImageFormatException or InvalidImageContentException or
            EndOfStreamException or NotSupportedException or InvalidMemoryOperationException)
        {
            throw new InvalidDataException("The query image could not be decoded.", exception);
        }
        finally
        {
            image?.Dispose();
        }
    }

    /// <summary>Creates a bounded first-frame decoder restricted to JPEG, PNG, WebP, and GIF.</summary>
    internal static DecoderOptions CreateBoundedRasterDecoder(int allocationLimitMegabytes, int accumulativeLimitMegabytes) => new()
    {
        Configuration = new Configuration(new JpegConfigurationModule(), new PngConfigurationModule(),
            new WebpConfigurationModule(), new GifConfigurationModule())
        {
            MaxDegreeOfParallelism = 1,
            MemoryAllocator = MemoryAllocator.Create(new MemoryAllocatorOptions
            {
                AllocationLimitMegabytes = allocationLimitMegabytes,
                AccumulativeAllocationLimitMegabytes = accumulativeLimitMegabytes,
                MaximumPoolSizeMegabytes = 0,
            }),
        },
        MaxFrames = 1,
    };

    /// <summary>Thresholds a 32 by 32 luminance sample of the orientation-corrected first frame into 64 bits.</summary>
    internal static long CalculatePerceptualHash(Image<Rgba32> image)
    {
        using var sample = image.Clone(operation => operation.Resize(HashSize, HashSize, KnownResamplers.Bicubic));
        var rows = new double[HashSize, LowFrequencySize];
        // The transform is separable. Keep just eight horizontal frequencies per row, then transform the columns.
        sample.ProcessPixelRows(accessor =>
        {
            for (var y = 0; y < HashSize; y++)
            {
                var row = accessor.GetRowSpan(y);
                for (var x = 0; x < HashSize; x++)
                {
                    var pixel = row[x];
                    var luminance = 0.299 * pixel.R + 0.587 * pixel.G + 0.114 * pixel.B;
                    // Composite onto white so invisible RGB values do not affect the hash.
                    luminance = 255 - (255 - luminance) * pixel.A / 255;
                    for (var u = 0; u < LowFrequencySize; u++)
                    {
                        rows[y, u] += luminance * DctBasis[u, x];
                    }
                }
            }
        });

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
