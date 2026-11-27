using System.Numerics;
using NetVips;
using Violet.Infrastructure.Imaging;
using Xunit;
using VipsImage = NetVips.Image;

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
        using var source = new MemoryStream(TestRasters.Png(CreatePattern(width, height)));

        var derivatives = await new ImageDerivativePipeline().CreateAsync(source, maxThumbnailEdge: 160, cancellationToken);
        Assert.Equal("image/png", derivatives.MimeType);
        Assert.Equal((width, height), (derivatives.Width, derivatives.Height));
        Assert.Equal(new RasterInfo("image/webp", expectedWidth, expectedHeight), TestRasters.Identify(derivatives.ThumbnailWebp));
        var preview = TestRasters.Decode(derivatives.ThumbnailWebp);
        Assert.NotEqual(TestRasters.PixelAt(preview, 0, 0), TestRasters.PixelAt(preview, expectedWidth / 2, expectedHeight / 2));
    }

    /// <summary>Generates a preview and a hash for a tall, thin raster without scaling up the thumbnail.</summary>
    [Fact]
    public async Task CreatesThumbnailForTallNarrowImage()
    {
        var token = TestContext.Current.CancellationToken;
        var bytes = TestRasters.Png(TestRasters.Create(1, 8192, (_, y) => (0, (byte)(y / 32), 0)));
        using var source = new MemoryStream(bytes);
        var pipeline = new ImageDerivativePipeline();
        var derivatives = await pipeline.CreateAsync(source, cancellationToken: token);

        Assert.Equal((1, 8192), (derivatives.Width, derivatives.Height));
        Assert.Equal(new RasterInfo("image/webp", 1, 320), TestRasters.Identify(derivatives.ThumbnailWebp));
        Assert.NotEqual(0, derivatives.Phash64);
    }

    /// <summary>Applies EXIF orientation before reporting display dimensions, generating previews, and hashing.</summary>
    [Fact]
    public async Task AppliesExifOrientationToDimensionsThumbnailAndHash()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var upright = CreatePattern(400, 200);
        // Orientation 6 (right, top) tells viewers to turn the stored pixels a quarter turn clockwise.
        using var uprightStream = new MemoryStream(TestRasters.Png(upright));
        using var rotatedStream = new MemoryStream(TestRasters.Png(upright.RotateCounterclockwise(), exifOrientation: 6));
        var pipeline = new ImageDerivativePipeline();

        var uprightDerivatives = await pipeline.CreateAsync(uprightStream, maxThumbnailEdge: 200, cancellationToken);
        var rotatedDerivatives = await pipeline.CreateAsync(rotatedStream, maxThumbnailEdge: 200, cancellationToken);
        Assert.Equal((400, 200), (rotatedDerivatives.Width, rotatedDerivatives.Height));
        Assert.Equal(uprightDerivatives.Phash64, rotatedDerivatives.Phash64);
        Assert.Equal(new RasterInfo("image/webp", 200, 100), TestRasters.Identify(rotatedDerivatives.ThumbnailWebp));
    }

    /// <summary>Pins the bits for a known image so future versions can compare hashes with existing records.</summary>
    [Fact]
    public async Task ProducesStableSignedHashForKnownPixels()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var source = new MemoryStream(TestRasters.Png(CreatePattern(32, 32)));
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
        var image = CreatePattern(320, 240);
        using var original = new MemoryStream(TestRasters.Png(image));
        using var similar = new MemoryStream(TestRasters.Jpeg(image.Resize(160, 120, ResamplingKernel.Bicubic), quality: 75));
        using var different = new MemoryStream(TestRasters.Png(TestRasters.Mirror(image)));
        var pipeline = new ImageDerivativePipeline();

        var target = await pipeline.ComputePerceptualHashAsync(original, cancellationToken);
        var near = await pipeline.ComputePerceptualHashAsync(similar, cancellationToken);
        var far = await pipeline.ComputePerceptualHashAsync(different, cancellationToken);
        Assert.InRange(BitOperations.PopCount(unchecked((ulong)(target ^ near))), 0, 8);
        Assert.InRange(BitOperations.PopCount(unchecked((ulong)(target ^ far))), 16, 64);
    }

    /// <summary>
    /// Pins hashes recorded for the fixtures, so stored hashes keep matching new captures
    /// of the same files and their lossless, lossy, and resized copies.
    /// </summary>
    [Theory]
    [InlineData("apple.png", "e4c69339c971319b")]
    [InlineData("car.png", "bcb0c34b2cb453cb")]
    [InlineData("catalogue.png", "bf19c066c6c03e3e")]
    public async Task KeepsHashesRecordedForExistingImages(string fixture, string expectedHash)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var bytes = await File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "LocalEnrichment", fixture), cancellationToken);
        var decoded = TestRasters.Decode(bytes);
        var pipeline = new ImageDerivativePipeline();
        var expected = Convert.ToInt64(expectedHash, 16);

        using var original = new MemoryStream(bytes);
        Assert.Equal(expected, await pipeline.ComputePerceptualHashAsync(original, cancellationToken));
        foreach (var copy in new[] { TestRasters.Webp(decoded), TestRasters.Jpeg(decoded, quality: 90),
            TestRasters.Png(decoded.Resize(decoded.Width / 2, decoded.Height / 2, ResamplingKernel.Bicubic)) })
        {
            using var stream = new MemoryStream(copy);
            var hash = await pipeline.ComputePerceptualHashAsync(stream, cancellationToken);
            Assert.InRange(BitOperations.PopCount(unchecked((ulong)(expected ^ hash))), 0, 2);
        }
    }

    /// <summary>Rejects formats outside JPEG, PNG, WebP, and GIF, and truncated files, even when libvips could read them.</summary>
    [Fact]
    public async Task RejectsOtherFormatsAndTruncatedImages()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var pattern = CreatePattern(64, 64);
        using var pixels = VipsImage.NewFromMemory(pattern.Pixels, pattern.Width, pattern.Height, 4, Enums.BandFormat.Uchar);
        byte[][] rejected =
        [
            pixels.TiffsaveBuffer(),
            "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"8\" height=\"8\"/>"u8.ToArray(),
            [0x42, 0x4D, 0, 0, 0, 0],
            TestRasters.Jpeg(pattern)[..200],
        ];
        foreach (var bytes in rejected)
        {
            using var source = new MemoryStream(bytes);
            await Assert.ThrowsAsync<InvalidDataException>(() => new ImageDerivativePipeline().CreateAsync(source, cancellationToken: cancellationToken));
        }
    }

    /// <summary>Builds an asymmetric grayscale image with the same shapes at different resolutions.</summary>
    private static RgbaImage CreatePattern(int width, int height) => TestRasters.Create(width, height, (x, y) =>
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

        return ((byte)intensity, (byte)intensity, (byte)intensity);
    });
}
