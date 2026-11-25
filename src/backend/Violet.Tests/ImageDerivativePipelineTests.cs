using System.Numerics;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.Formats.Jpeg;
using SixLabors.ImageSharp.Formats.Png;
using SixLabors.ImageSharp.Formats.Webp;
using SixLabors.ImageSharp.Metadata.Profiles.Exif;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;
using Violet.Infrastructure.Imaging;
using Xunit;

namespace Violet.Tests;

/// <summary>Tests the output of the WebP and perceptual hash pipeline.</summary>
public sealed class ImageDerivativePipelineTests
{
    /// <summary>Decodes the generated thumbnail and checks that scaling preserves aspect ratio and never enlarges an image.</summary>
    [Theory]
    [InlineData(640, 320, 160, 80)]
    [InlineData(300, 600, 80, 160)]
    [InlineData(40, 20, 40, 20)]
    public async Task CreatesWebpThumbnailWithinBounds(int width, int height, int expectedWidth, int expectedHeight)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var original = CreatePattern(width, height);
        using var source = new MemoryStream();
        await original.SaveAsync(source, new PngEncoder(), cancellationToken);
        source.Position = 0;

        var derivatives = await new ImageDerivativePipeline().CreateAsync(source, maxThumbnailEdge: 160, cancellationToken);
        Assert.Equal("image/png", derivatives.MimeType);
        Assert.Equal((width, height), (derivatives.Width, derivatives.Height));
        using var preview = Image.Load<Rgba32>(derivatives.ThumbnailWebp);
        Assert.Equal(WebpFormat.Instance, preview.Metadata.DecodedImageFormat);
        Assert.Equal((expectedWidth, expectedHeight), (preview.Width, preview.Height));
        Assert.NotEqual(preview[0, 0], preview[expectedWidth / 2, expectedHeight / 2]);
    }

    /// <summary>Applies EXIF orientation before reporting display dimensions, generating previews, and hashing.</summary>
    [Fact]
    public async Task AppliesExifOrientationToDimensionsThumbnailAndHash()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var upright = CreatePattern(400, 200);
        using var rotatedEncoded = upright.Clone(operation => operation.Rotate(RotateMode.Rotate270));
        var exif = new ExifProfile();
        exif.SetValue(ExifTag.Orientation, ExifOrientationMode.RightTop);
        rotatedEncoded.Metadata.ExifProfile = exif;
        using var uprightStream = new MemoryStream();
        using var rotatedStream = new MemoryStream();
        await upright.SaveAsync(uprightStream, new PngEncoder(), cancellationToken);
        await rotatedEncoded.SaveAsync(rotatedStream, new PngEncoder(), cancellationToken);
        uprightStream.Position = rotatedStream.Position = 0;
        var pipeline = new ImageDerivativePipeline();

        var uprightDerivatives = await pipeline.CreateAsync(uprightStream, maxThumbnailEdge: 200, cancellationToken);
        var rotatedDerivatives = await pipeline.CreateAsync(rotatedStream, maxThumbnailEdge: 200, cancellationToken);
        Assert.Equal((400, 200), (rotatedDerivatives.Width, rotatedDerivatives.Height));
        Assert.Equal(uprightDerivatives.Phash64, rotatedDerivatives.Phash64);
        using var preview = Image.Load<Rgba32>(rotatedDerivatives.ThumbnailWebp);
        Assert.Equal((200, 100), (preview.Width, preview.Height));
    }

    /// <summary>Pins the bits for a known image so future versions can compare hashes with existing records.</summary>
    [Fact]
    public async Task ProducesStableSignedHashForKnownPixels()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var original = CreatePattern(32, 32);
        using var source = new MemoryStream();
        await original.SaveAsync(source, new PngEncoder(), cancellationToken);
        source.Position = 0;
        var pipeline = new ImageDerivativePipeline();

        var derivatives = await pipeline.CreateAsync(source, cancellationToken: cancellationToken);
        Assert.Equal(unchecked((long)0x865639486b9de369UL), derivatives.Phash64);
        source.Position = 0;
        Assert.Equal(derivatives.Phash64, await pipeline.ComputePerceptualHashAsync(source, cancellationToken));
    }

    /// <summary>Recompression and resizing preserve more hash bits than changing the image layout.</summary>
    [Fact]
    public async Task KeepsRecompressedAndResizedImagesCloseByHammingDistance()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var image = CreatePattern(320, 240);
        using var similarImage = image.Clone(operation => operation.Resize(160, 120));
        using var differentImage = image.Clone(operation => operation.Flip(FlipMode.Horizontal));
        using var original = new MemoryStream();
        using var similar = new MemoryStream();
        using var different = new MemoryStream();
        await image.SaveAsync(original, new PngEncoder(), cancellationToken);
        await similarImage.SaveAsync(similar, new JpegEncoder { Quality = 75 }, cancellationToken);
        await differentImage.SaveAsync(different, new PngEncoder(), cancellationToken);
        original.Position = similar.Position = different.Position = 0;
        var pipeline = new ImageDerivativePipeline();

        var target = await pipeline.ComputePerceptualHashAsync(original, cancellationToken);
        var near = await pipeline.ComputePerceptualHashAsync(similar, cancellationToken);
        var far = await pipeline.ComputePerceptualHashAsync(different, cancellationToken);
        Assert.InRange(BitOperations.PopCount(unchecked((ulong)(target ^ near))), 0, 8);
        Assert.InRange(BitOperations.PopCount(unchecked((ulong)(target ^ far))), 16, 64);
    }

    /// <summary>Builds an asymmetric grayscale image with the same shapes at different resolutions.</summary>
    private static Image<Rgba32> CreatePattern(int width, int height)
    {
        var image = new Image<Rgba32>(width, height);
        image.ProcessPixelRows(accessor =>
        {
            for (var y = 0; y < height; y++)
            {
                var row = accessor.GetRowSpan(y);
                for (var x = 0; x < width; x++)
                {
                    var normalizedX = x * 100 / width;
                    var normalizedY = y * 100 / height;
                    var intensity = 30 + (normalizedX + normalizedY) / 3;
                    if (normalizedX is >= 10 and < 42 && normalizedY is >= 15 and < 70)
                    {
                        intensity += 92;
                    }

                    if ((normalizedX - 72) * (normalizedX - 72) + (normalizedY - 32) * (normalizedY - 32) < 330)
                    {
                        intensity += 106;
                    }

                    if (normalizedY > 67 && normalizedX > normalizedY - 42)
                    {
                        intensity += 45;
                    }

                    row[x] = new Rgba32((byte)intensity, (byte)intensity, (byte)intensity);
                }
            }
        });
        return image;
    }
}
