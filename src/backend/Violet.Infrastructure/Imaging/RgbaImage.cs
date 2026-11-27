using System.Numerics;

namespace Violet.Infrastructure.Imaging;

/// <summary>A rectangle of pixels given by its left and top edges and its exclusive right and bottom edges.</summary>
internal readonly record struct PixelRegion(int Left, int Top, int Right, int Bottom)
{
    /// <summary>Number of columns in the region.</summary>
    internal int Width => Right - Left;

    /// <summary>Number of rows in the region.</summary>
    internal int Height => Bottom - Top;
}

/// <summary>
/// A separable resampling filter. Filter weights and support radii match the bicubic, triangle, box, and Lanczos3
/// formulas used to index stored perceptual hashes and local model vectors.
/// </summary>
internal sealed class ResamplingKernel
{
    private const float SincEpsilon = 0.001f;
    private readonly Func<float, float> weight;

    private ResamplingKernel(double radius, Func<float, float> weight)
    {
        Radius = radius;
        this.weight = weight;
    }

    /// <summary>Averages the source pixels that fall inside each destination pixel.</summary>
    internal static ResamplingKernel Box { get; } = new(0.5, x => x is > -0.5f and <= 0.5f ? 1 : 0);

    /// <summary>Linear interpolation over the nearest pixels.</summary>
    internal static ResamplingKernel Triangle { get; } = new(1, x =>
    {
        x = Math.Abs(x);
        return x < 1 ? 1 - x : 0;
    });

    /// <summary>Catmull-Rom style cubic convolution (a = -0.5).</summary>
    internal static ResamplingKernel Bicubic { get; } = new(2, x =>
    {
        x = Math.Abs(x);
        return x <= 1 ? (1.5f * x - 2.5f) * x * x + 1 : x < 2 ? ((-0.5f * x + 2.5f) * x - 4) * x + 2 : 0;
    });

    /// <summary>Three-lobed Lanczos windowed sinc.</summary>
    internal static ResamplingKernel Lanczos3 { get; } = new(3, x =>
    {
        x = Math.Abs(x);
        return x < 3 ? Sinc(x) * Sinc(x / 3) : 0;
    });

    /// <summary>Support of the filter at a scale of one.</summary>
    internal double Radius { get; }

    /// <summary>Evaluates the filter at a distance measured in source pixels divided by the downscale factor.</summary>
    internal float WeightAt(float distance) => weight(distance);

    /// <summary>Normalized sinc that treats tiny inputs and outputs as exact values.</summary>
    private static float Sinc(float x)
    {
        if (MathF.Abs(x) <= SincEpsilon)
        {
            return 1;
        }
        x *= MathF.PI;
        var result = MathF.Sin(x) / x;
        return MathF.Abs(result) < SincEpsilon ? 0 : result;
    }
}

/// <summary>
/// An 8-bit straight-alpha RGBA image in managed memory, with crop, rotation, and resampling operations for
/// thumbnails, perceptual hashes, and local model inputs.
/// </summary>
internal sealed class RgbaImage
{
    /// <summary>Wraps tightly packed RGBA rows. The array becomes owned by the image.</summary>
    internal RgbaImage(int width, int height, byte[] pixels)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        if (pixels.LongLength != 4L * width * height)
        {
            throw new ArgumentException("The pixel buffer does not match the image size.", nameof(pixels));
        }
        Width = width;
        Height = height;
        Pixels = pixels;
    }

    /// <summary>Number of columns.</summary>
    internal int Width { get; }

    /// <summary>Number of rows.</summary>
    internal int Height { get; }

    /// <summary>Row-major R, G, B, A bytes without padding.</summary>
    internal byte[] Pixels { get; }

    /// <summary>Copies one rectangle into a new image.</summary>
    internal RgbaImage Crop(PixelRegion region)
    {
        if (region.Left < 0 || region.Top < 0 || region.Right > Width || region.Bottom > Height || region.Width <= 0 || region.Height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(region));
        }
        var pixels = new byte[4 * region.Width * region.Height];
        for (var y = 0; y < region.Height; y++)
        {
            Pixels.AsSpan(4 * ((region.Top + y) * Width + region.Left), 4 * region.Width).CopyTo(pixels.AsSpan(4 * y * region.Width));
        }
        return new RgbaImage(region.Width, region.Height, pixels);
    }

    /// <summary>Rotates a quarter turn counterclockwise, so the top-right corner becomes the top-left.</summary>
    internal RgbaImage RotateCounterclockwise()
    {
        var pixels = new byte[Pixels.Length];
        for (var y = 0; y < Height; y++)
        {
            for (var x = 0; x < Width; x++)
            {
                var target = (Width - 1 - x) * Height + y;
                Pixels.AsSpan(4 * (y * Width + x), 4).CopyTo(pixels.AsSpan(4 * target));
            }
        }
        return new RgbaImage(Height, Width, pixels);
    }

    /// <summary>Scales down to fit a square of <paramref name="maxEdge"/> pixels, keeping the aspect ratio; smaller images are copied.</summary>
    internal RgbaImage ResizeToFit(int maxEdge, ResamplingKernel kernel)
    {
        if (Width <= maxEdge && Height <= maxEdge)
        {
            return Resize(Width, Height, kernel);
        }
        var (width, height) = FitWithin(Width, Height, maxEdge);
        return Resize(width, height, kernel);
    }

    /// <summary>Computes the largest size within a square that keeps the aspect ratio. The shorter edge rounds halves to even.</summary>
    internal static (int Width, int Height) FitWithin(int width, int height, int maxEdge)
    {
        if (height / (float)width < 1)
        {
            return (maxEdge, Math.Max(1, (int)MathF.Round(height * (maxEdge / (float)width))));
        }
        return (Math.Max(1, (int)MathF.Round(width * (maxEdge / (float)height))), maxEdge);
    }

    /// <summary>
    /// Resamples each axis separately. Colors are weighted by alpha so transparent pixels do not bleed into their
    /// neighbors. The same size returns a copy.
    /// </summary>
    internal RgbaImage Resize(int width, int height, ResamplingKernel kernel)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        if (width == Width && height == Height)
        {
            return new RgbaImage(width, height, (byte[])Pixels.Clone());
        }

        // Downscale first if the width grows and the height shrinks. A thin, tall image must not expand
        // to its original height times the new width just to compute a small square pHash sample.
        var isVerticalFirst = width > Width && height < Height;
        var (sourceWidth, sourceHeight, targetWidth, targetHeight) = isVerticalFirst
            ? (Height, Width, height, width) : (Width, Height, width, height);
        var columns = KernelWindow.Create(sourceWidth, targetWidth, kernel);
        var rows = KernelWindow.Create(sourceHeight, targetHeight, kernel);
        // Store the first pass column-major so the second pass reads contiguous values.
        var intermediate = new Vector4[targetWidth * sourceHeight];
        var sourceRow = new Vector4[sourceWidth];
        for (var y = 0; y < sourceHeight; y++)
        {
            for (var x = 0; x < sourceWidth; x++)
            {
                var offset = 4 * (isVerticalFirst ? x * Width + y : y * Width + x);
                var alpha = Pixels[offset + 3] / 255f;
                sourceRow[x] = new Vector4(Pixels[offset] / 255f * alpha, Pixels[offset + 1] / 255f * alpha,
                    Pixels[offset + 2] / 255f * alpha, alpha);
            }
            for (var x = 0; x < targetWidth; x++)
            {
                intermediate[x * sourceHeight + y] = columns[x].Convolve(sourceRow);
            }
        }

        var pixels = new byte[4 * width * height];
        for (var y = 0; y < targetHeight; y++)
        {
            var window = rows[y];
            for (var x = 0; x < targetWidth; x++)
            {
                var value = window.Convolve(intermediate.AsSpan(x * sourceHeight, sourceHeight));
                var alpha = value.W;
                var color = alpha == 0 ? Vector4.Zero : new Vector4(value.X / alpha, value.Y / alpha, value.Z / alpha, alpha);
                var offset = 4 * (isVerticalFirst ? x * width + y : y * width + x);
                pixels[offset] = ToByte(color.X);
                pixels[offset + 1] = ToByte(color.Y);
                pixels[offset + 2] = ToByte(color.Z);
                pixels[offset + 3] = ToByte(color.W);
            }
        }
        return new RgbaImage(width, height, pixels);
    }

    /// <summary>Scales a unit value to a byte, rounding halves up and clamping out-of-range values.</summary>
    private static byte ToByte(float value) => (byte)Math.Clamp(value * 255 + 0.5f, 0, 255);

    /// <summary>Normalized filter weights for one destination pixel and the first source index they apply to.</summary>
    private readonly record struct KernelWindow(int Start, float[] Weights)
    {
        private const double Tolerance = 1e-8;

        /// <summary>Centers each destination pixel on the source grid and widens the filter by the downscale factor.</summary>
        internal static KernelWindow[] Create(int sourceSize, int destinationSize, ResamplingKernel kernel)
        {
            var ratio = (double)sourceSize / destinationSize;
            var scale = Math.Max(1, ratio);
            var radius = (int)Math.Ceiling(scale * kernel.Radius - Tolerance);
            var windows = new KernelWindow[destinationSize];
            var values = new double[2 * radius + 2];
            for (var i = 0; i < destinationSize; i++)
            {
                var center = (i + 0.5) * ratio - 0.5;
                var left = Math.Max(0, (int)Math.Ceiling(center - radius - Tolerance));
                var right = Math.Min(sourceSize - 1, (int)Math.Floor(center + radius + Tolerance));
                var length = right - left + 1;
                var sum = 0d;
                for (var j = left; j <= right; j++)
                {
                    double value = kernel.WeightAt((float)((j - center) / scale));
                    values[j - left] = value;
                    sum += value;
                }
                var weights = new float[length];
                for (var j = 0; j < length; j++)
                {
                    weights[j] = (float)(sum > 0 ? values[j] / sum : values[j]);
                }
                windows[i] = new KernelWindow(left, weights);
            }
            return windows;
        }

        /// <summary>Sums the weighted source values covered by this window.</summary>
        internal Vector4 Convolve(ReadOnlySpan<Vector4> source)
        {
            var result = Vector4.Zero;
            var covered = source.Slice(Start, Weights.Length);
            for (var i = 0; i < Weights.Length; i++)
            {
                result += covered[i] * Weights[i];
            }
            return result;
        }
    }
}
