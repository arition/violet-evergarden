using NetVips;
using VipsImage = NetVips.Image;

namespace Violet.Infrastructure.Imaging;

/// <summary>Format and stored dimensions read from an image header, before EXIF orientation is applied.</summary>
internal readonly record struct RasterInfo(string MimeType, int Width, int Height);

/// <summary>
/// Decodes and encodes JPEG, PNG, WebP, and GIF through libvips. Only those four loaders can run in this process, and
/// each call names its loader explicitly instead of letting libvips sniff the bytes.
/// </summary>
internal static class RasterCodec
{
    internal const string JpegMimeType = "image/jpeg";
    internal const string PngMimeType = "image/png";
    internal const string WebpMimeType = "image/webp";
    internal const string GifMimeType = "image/gif";
    private const string UnsupportedFormatMessage = "The image must be a JPEG, PNG, WebP, or GIF.";
    private static readonly string[] AllowedLoaders = ["VipsForeignLoadJpeg", "VipsForeignLoadPng", "VipsForeignLoadWebp", "VipsForeignLoadNsgif"];

    /// <summary>Restricts libvips before any image is opened.</summary>
    static RasterCodec()
    {
        if (!ModuleInitializer.VipsInitialized)
        {
            throw new InvalidOperationException("The libvips native library could not be loaded.", ModuleInitializer.Exception);
        }
        // Uploads are untrusted. Keep no decoded pixels in the operation cache and allow only the four raster loaders.
        Cache.Max = 0;
        NetVips.NetVips.Concurrency = 1;
        NetVips.NetVips.BlockUntrusted = true;
        Operation.Block("VipsForeignLoad", true);
        foreach (var loader in AllowedLoaders)
        {
            Operation.Block(loader, false);
        }
    }

    /// <summary>Recognizes JPEG, PNG, WebP, and GIF signatures without decoding pixels; returns null for anything else.</summary>
    internal static string? DetectMimeType(ReadOnlySpan<byte> bytes) => bytes switch
    {
        [0xFF, 0xD8, 0xFF, ..] => JpegMimeType,
        [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A, ..] => PngMimeType,
        [(byte)'G', (byte)'I', (byte)'F', (byte)'8', (byte)'7' or (byte)'9', (byte)'a', ..] => GifMimeType,
        [(byte)'R', (byte)'I', (byte)'F', (byte)'F', _, _, _, _, (byte)'W', (byte)'E', (byte)'B', (byte)'P', ..] => WebpMimeType,
        _ => null,
    };

    /// <summary>Reads the format and stored size from the header. Throws <see cref="InvalidDataException"/> for other content.</summary>
    internal static RasterInfo Identify(byte[] bytes)
    {
        var mimeType = DetectMimeType(bytes) ?? throw new InvalidDataException(UnsupportedFormatMessage);
        try
        {
            using var image = Load(bytes, mimeType, shrink: 1);
            return new RasterInfo(mimeType, image.Width, image.Height);
        }
        catch (VipsException exception)
        {
            throw new InvalidDataException("The image header could not be read.", exception);
        }
    }

    /// <summary>
    /// Decodes every pixel of the first frame without keeping them, to reject truncated or corrupt files.
    /// </summary>
    internal static void Verify(byte[] bytes, string mimeType)
    {
        try
        {
            using var image = Load(bytes, mimeType, shrink: 1);
            _ = image.Avg();
        }
        catch (VipsException exception)
        {
            throw new InvalidDataException("The image could not be decoded.", exception);
        }
    }

    /// <summary>
    /// Decodes the first frame upright as straight-alpha RGBA, reading the format from the file signature. With
    /// <paramref name="maxEdge"/>, larger images are box-filtered to fit that square and JPEGs use DCT shrink during load.
    /// </summary>
    internal static RgbaImage Decode(byte[] bytes, int? maxEdge = null) =>
        Decode(bytes, DetectMimeType(bytes) ?? throw new InvalidDataException(UnsupportedFormatMessage), maxEdge);

    /// <summary>
    /// Decodes the first frame upright as straight-alpha RGBA. With <paramref name="maxEdge"/>, larger images are
    /// box-filtered to fit that square, and JPEGs use the decoder's DCT scaling to avoid allocating every pixel.
    /// Callers check the header size against their limits first.
    /// </summary>
    internal static RgbaImage Decode(byte[] bytes, string mimeType, int? maxEdge = null)
    {
        try
        {
            var shrink = 1;
            if (maxEdge is { } edge && mimeType == JpegMimeType)
            {
                using var header = Load(bytes, mimeType, shrink: 1);
                var longestEdge = Math.Max(header.Width, header.Height);
                while (shrink < 8 && (longestEdge + 2 * shrink - 1) / (2 * shrink) >= edge)
                {
                    shrink *= 2;
                }
            }
            using var loaded = Load(bytes, mimeType, shrink);
            using var upright = loaded.Autorot();
            using var rgb = upright.Interpretation == Enums.Interpretation.Srgb ? upright.Copy() : upright.Colourspace(Enums.Interpretation.Srgb);
            using var ucharRgb = rgb.Format == Enums.BandFormat.Uchar ? rgb.Copy() : rgb.Cast(Enums.BandFormat.Uchar);
            using var rgba = ucharRgb.HasAlpha() ? ucharRgb.Copy() : ucharRgb.Bandjoin(255);
            if (rgba.Bands != 4)
            {
                throw new InvalidDataException("The image does not have RGB color channels.");
            }
            var image = new RgbaImage(rgba.Width, rgba.Height, rgba.WriteToMemory<byte>());
            return maxEdge is { } limit && Math.Max(image.Width, image.Height) > limit
                ? image.ResizeToFit(limit, ResamplingKernel.Box) : image;
        }
        catch (VipsException exception)
        {
            throw new InvalidDataException("The image could not be decoded.", exception);
        }
    }

    /// <summary>Encodes a lossy WebP without metadata. Opaque images carry no alpha channel.</summary>
    internal static byte[] EncodeWebp(RgbaImage image, int quality)
    {
        using var pixels = VipsImage.NewFromMemory(image.Pixels, image.Width, image.Height, 4, Enums.BandFormat.Uchar);
        return pixels.WebpsaveBuffer(q: quality, keep: Enums.ForeignKeep.None);
    }

    /// <summary>Composites transparency onto white and encodes a baseline JPEG without metadata.</summary>
    internal static byte[] EncodeJpegOnWhite(RgbaImage image, int quality)
    {
        using var pixels = VipsImage.NewFromMemory(image.Pixels, image.Width, image.Height, 4, Enums.BandFormat.Uchar);
        using var flattened = pixels.Flatten(background: [255, 255, 255]);
        return flattened.JpegsaveBuffer(q: quality, keep: Enums.ForeignKeep.None);
    }

    /// <summary>Opens a lazily decoded first frame with the loader for the detected format and fails on decoder errors.</summary>
    private static VipsImage Load(byte[] bytes, string mimeType, int shrink) => mimeType switch
    {
        JpegMimeType => VipsImage.JpegloadBuffer(bytes, shrink: shrink, failOn: Enums.FailOn.Error),
        PngMimeType => VipsImage.PngloadBuffer(bytes, failOn: Enums.FailOn.Error),
        WebpMimeType => VipsImage.WebploadBuffer(bytes, page: 0, n: 1, failOn: Enums.FailOn.Error),
        GifMimeType => VipsImage.GifloadBuffer(bytes, n: 1, page: 0, failOn: Enums.FailOn.Error),
        _ => throw new InvalidDataException(UnsupportedFormatMessage),
    };
}
