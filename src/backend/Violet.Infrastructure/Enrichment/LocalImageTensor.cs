using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace Violet.Infrastructure.Enrichment;

/// <summary>Builds the float NCHW inputs shared by the CPU image models.</summary>
internal static class LocalImageTensor
{
    /// <summary>Composites transparency onto white, scales bytes to [-1, 1], and zero-pads on the right.</summary>
    internal static float[] Create(Image<Rgba32> image, int tensorWidth, bool useBgr)
    {
        var plane = tensorWidth * image.Height;
        var tensor = new float[3 * plane];
        var red = useBgr ? 2 * plane : 0;
        var blue = useBgr ? 0 : 2 * plane;
        image.ProcessPixelRows(accessor =>
        {
            for (var y = 0; y < accessor.Height; y++)
            {
                var row = accessor.GetRowSpan(y);
                for (var x = 0; x < row.Length; x++)
                {
                    var pixel = row[x];
                    var index = y * tensorWidth + x;
                    var scale = 2f / (255 * 255) * pixel.A;
                    tensor[red + index] = 1 - (255 - pixel.R) * scale;
                    tensor[plane + index] = 1 - (255 - pixel.G) * scale;
                    tensor[blue + index] = 1 - (255 - pixel.B) * scale;
                }
            }
        });
        return tensor;
    }
}
