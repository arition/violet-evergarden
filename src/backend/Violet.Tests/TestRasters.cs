using NetVips;
using Violet.Infrastructure.Imaging;
using VipsImage = NetVips.Image;

namespace Violet.Tests;

/// <summary>Builds synthetic pixels, encodes them in the accepted raster formats, and reads encoded images back.</summary>
internal static class TestRasters
{
    /// <summary>Fills an opaque image with one color.</summary>
    internal static RgbaImage Solid(int width, int height, byte red, byte green, byte blue) =>
        Create(width, height, (_, _) => (red, green, blue));

    /// <summary>Creates an opaque image from a color for each column and row.</summary>
    internal static RgbaImage Create(int width, int height, Func<int, int, (byte Red, byte Green, byte Blue)> color)
    {
        var pixels = new byte[4 * width * height];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var (red, green, blue) = color(x, y);
                var offset = 4 * (y * width + x);
                (pixels[offset], pixels[offset + 1], pixels[offset + 2], pixels[offset + 3]) = (red, green, blue, 255);
            }
        }
        return new RgbaImage(width, height, pixels);
    }

    /// <summary>Encodes a PNG, optionally with an EXIF orientation that viewers apply before display.</summary>
    internal static byte[] Png(RgbaImage image, int? exifOrientation = null)
    {
        using var pixels = Open(image);
        if (exifOrientation is not { } orientation)
        {
            return pixels.PngsaveBuffer();
        }
        using var tagged = pixels.Mutate(mutable => mutable.Set(GValue.GIntType, "orientation", orientation));
        return tagged.PngsaveBuffer();
    }

    /// <summary>Encodes a baseline JPEG at the given quality.</summary>
    internal static byte[] Jpeg(RgbaImage image, int quality = 75)
    {
        using var pixels = Open(image);
        using var opaque = pixels.Flatten(background: [255, 255, 255]);
        return opaque.JpegsaveBuffer(q: quality);
    }

    /// <summary>Encodes a lossless WebP.</summary>
    internal static byte[] Webp(RgbaImage image)
    {
        using var pixels = Open(image);
        return pixels.WebpsaveBuffer(lossless: true);
    }

    /// <summary>Reads the format and stored size of an encoded image.</summary>
    internal static RasterInfo Identify(byte[] bytes) => RasterCodec.Identify(bytes);

    /// <summary>Decodes the upright first frame of an encoded image.</summary>
    internal static RgbaImage Decode(byte[] bytes) => RasterCodec.Decode(bytes);

    /// <summary>Flips an image horizontally.</summary>
    internal static RgbaImage Mirror(RgbaImage image) => Create(image.Width, image.Height, (x, y) =>
    {
        var (red, green, blue, _) = PixelAt(image, image.Width - 1 - x, y);
        return (red, green, blue);
    });

    /// <summary>Reads one pixel as red, green, blue, and alpha.</summary>
    internal static (byte Red, byte Green, byte Blue, byte Alpha) PixelAt(RgbaImage image, int x, int y)
    {
        var offset = 4 * (y * image.Width + x);
        return (image.Pixels[offset], image.Pixels[offset + 1], image.Pixels[offset + 2], image.Pixels[offset + 3]);
    }

    /// <summary>Wraps the pixel buffer as a four-band sRGB libvips image.</summary>
    private static VipsImage Open(RgbaImage image) =>
        VipsImage.NewFromMemory(image.Pixels, image.Width, image.Height, 4, Enums.BandFormat.Uchar);
}
