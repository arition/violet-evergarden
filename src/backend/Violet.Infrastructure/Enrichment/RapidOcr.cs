using System.Text;
using Microsoft.ML.OnnxRuntime;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;

namespace Violet.Infrastructure.Enrichment;

/// <summary>Detects text regions and reads them with the RapidOCR PP-OCRv4 ONNX models.</summary>
internal sealed class RapidOcr(OnnxCpuModel detector, OnnxCpuModel recognizer)
{
    internal const int MaxImageEdge = 1280;
    private const int MaxRegions = 48;
    private const int LineHeight = 48;
    private const int MinLineWidth = 320;
    private const int MaxLineWidth = 640;
    private const float PixelThreshold = 0.3f;
    private const float ConfidenceThreshold = 0.5f;
    private const int MinRegionPixels = 8;
    private const int MinBoxEdge = 3;
    private const int LineSortBucketPixels = 12;
    private const double VerticalAspectRatio = 1.5;
    private const double BoxUnclipFactor = 0.8;
    private readonly string[] alphabet = ["", .. recognizer.Metadata["character"].Split('\n'), " "];

    /// <summary>Runs DB text detection, then reads the largest text regions in approximate reading order.</summary>
    internal string ExtractText(Image<Rgba32> image, CancellationToken cancellationToken)
    {
        // The detector downsamples by 32. Round up so that small inputs still reach every layer.
        var width = RoundUp(image.Width, 32);
        var height = RoundUp(image.Height, 32);
        using var resized = image.Clone(operation => operation.Resize(width, height, KnownResamplers.Triangle));
        var regions = detector.Run(LocalImageTensor.Create(resized, width, useBgr: true), [1, 3, height, width],
            output => FindTextRegions(output, width, height, cancellationToken), cancellationToken);
        var lines = new List<string>(regions.Length);
        foreach (var region in regions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var line = Recognize(resized, region, cancellationToken);
            if (line.Length > 0)
            {
                lines.Add(line);
            }
        }
        return string.Join('\n', lines);
    }

    /// <summary>Finds connected regions on the DB probability map and expands them to include the full glyphs.</summary>
    private static Rectangle[] FindTextRegions(OrtValue output, int width, int height, CancellationToken cancellationToken)
    {
        var probabilities = output.GetTensorDataAsSpan<float>();
        if (probabilities.Length != width * height)
        {
            throw new InvalidDataException("Unexpected RapidOCR detector output size.");
        }

        var remaining = new bool[probabilities.Length];
        for (var index = 0; index < remaining.Length; index++)
        {
            remaining[index] = probabilities[index] >= PixelThreshold;
        }
        var queue = new int[remaining.Length];
        var regions = new PriorityQueue<Rectangle, int>();
        for (var y = 0; y < height; y++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            for (var x = 0; x < width; x++)
            {
                var start = y * width + x;
                if (!remaining[start])
                {
                    continue;
                }
                var top = y;
                var bottom = y;
                var left = x;
                var right = x;
                var score = 0f;
                var count = 1;
                queue[0] = start;
                remaining[start] = false;
                for (var i = 0; i < count; i++)
                {
                    var index = queue[i];
                    var px = index % width;
                    var py = index / width;
                    score += probabilities[index];
                    top = Math.Min(top, py);
                    bottom = Math.Max(bottom, py);
                    left = Math.Min(left, px);
                    right = Math.Max(right, px);
                    for (var ny = Math.Max(0, py - 1); ny <= Math.Min(height - 1, py + 1); ny++)
                    {
                        for (var nx = Math.Max(0, px - 1); nx <= Math.Min(width - 1, px + 1); nx++)
                        {
                            var next = ny * width + nx;
                            if (remaining[next])
                            {
                                remaining[next] = false;
                                queue[count++] = next;
                            }
                        }
                    }
                }

                var boxWidth = right - left + 1;
                var boxHeight = bottom - top + 1;
                if (count < MinRegionPixels || score < ConfidenceThreshold * count || Math.Min(boxWidth, boxHeight) < MinBoxEdge)
                {
                    continue;
                }
                var padding = (int)Math.Ceiling(BoxUnclipFactor * boxWidth * boxHeight / (boxWidth + boxHeight));
                var box = Rectangle.FromLTRB(Math.Max(0, left - padding), Math.Max(0, top - padding),
                    Math.Min(width, right + padding + 1), Math.Min(height, bottom + padding + 1));
                regions.Enqueue(box, count);
                if (regions.Count > MaxRegions)
                {
                    regions.Dequeue();
                }
            }
        }
        return regions.UnorderedItems.Select(item => item.Element)
            .OrderBy(box => box.Top / LineSortBucketPixels).ThenBy(box => box.Left).ToArray();
    }

    /// <summary>Resizes one region and zero-pads the normalized tensor to the recognizer's input width.</summary>
    private string Recognize(Image<Rgba32> image, Rectangle region, CancellationToken cancellationToken)
    {
        var shouldRotate = region.Height > region.Width * VerticalAspectRatio;
        var aspectRatio = shouldRotate ? (double)region.Height / region.Width : (double)region.Width / region.Height;
        var width = Math.Clamp((int)Math.Ceiling(LineHeight * aspectRatio), 1, MaxLineWidth);
        var tensorWidth = Math.Max(MinLineWidth, RoundUp(width, 8));
        using var crop = image.Clone(operation =>
        {
            operation.Crop(region);
            if (shouldRotate)
            {
                operation.Rotate(RotateMode.Rotate270);
            }
            operation.Resize(width, LineHeight, KnownResamplers.Triangle);
        });
        return recognizer.Run(LocalImageTensor.Create(crop, tensorWidth, useBgr: true), [1, 3, LineHeight, tensorWidth],
            DecodeLine, cancellationToken);
    }

    /// <summary>Greedily decodes CTC rows, dropping blanks and consecutive duplicate labels.</summary>
    private string DecodeLine(OrtValue output)
    {
        var shape = output.GetTensorTypeAndShape().Shape;
        if (shape.Length != 3 || shape[0] != 1 || shape[2] != alphabet.Length)
        {
            throw new InvalidDataException("RapidOCR output does not match its character dictionary.");
        }
        var probabilities = output.GetTensorDataAsSpan<float>();
        var text = new StringBuilder();
        var previous = 0;
        var count = 0;
        var score = 0f;
        for (var index = 0; index < probabilities.Length; index += alphabet.Length)
        {
            var row = probabilities.Slice(index, alphabet.Length);
            var best = 0;
            for (var candidate = 1; candidate < row.Length; candidate++)
            {
                if (row[candidate] > row[best])
                {
                    best = candidate;
                }
            }
            if (best != 0 && best != previous)
            {
                text.Append(alphabet[best]);
                count++;
                score += row[best];
            }
            previous = best;
        }
        return score >= ConfidenceThreshold * count ? text.ToString().Trim() : "";
    }

    /// <summary>Rounds up to the network stride.</summary>
    private static int RoundUp(int size, int stride) => (size + stride - 1) / stride * stride;
}
