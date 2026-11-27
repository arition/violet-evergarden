using Violet.Infrastructure.Imaging;

namespace Violet.Infrastructure.Enrichment;

/// <summary>Builds the float NCHW inputs shared by the CPU image models.</summary>
internal static class LocalImageTensor
{
    /// <summary>Composites transparency onto white, scales bytes to [-1, 1], and zero-pads on the right.</summary>
    internal static float[] Create(RgbaImage image, int tensorWidth, bool useBgr)
    {
        var plane = tensorWidth * image.Height;
        var tensor = new float[3 * plane];
        var red = useBgr ? 2 * plane : 0;
        var blue = useBgr ? 0 : 2 * plane;
        var pixels = image.Pixels;
        for (var y = 0; y < image.Height; y++)
        {
            for (var x = 0; x < image.Width; x++)
            {
                var offset = 4 * (y * image.Width + x);
                var index = y * tensorWidth + x;
                var scale = 2f / (255 * 255) * pixels[offset + 3];
                tensor[red + index] = 1 - (255 - pixels[offset]) * scale;
                tensor[plane + index] = 1 - (255 - pixels[offset + 1]) * scale;
                tensor[blue + index] = 1 - (255 - pixels[offset + 2]) * scale;
            }
        }
        return tensor;
    }
}
