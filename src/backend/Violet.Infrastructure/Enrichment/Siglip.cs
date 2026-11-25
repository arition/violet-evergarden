using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.Tokenizers;
using Pgvector;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using SixLabors.ImageSharp.Processing;
using Violet.Infrastructure.Persistence;

namespace Violet.Infrastructure.Enrichment;

/// <summary>Encodes images and text in the shared SigLIP-base patch16-224 space.</summary>
internal sealed class Siglip(OnnxCpuModel vision, OnnxCpuModel text, SentencePieceTokenizer tokenizer)
{
    private const int ImageSize = 224;
    private const int TokenCount = 64;
    private const int EndOrPadToken = 1;

    /// <summary>Resizes to the model's square input and encodes normalized RGB pixels.</summary>
    internal Vector EncodeImage(Image<Rgba32> image, CancellationToken cancellationToken)
    {
        using var resized = image.Clone(operation => operation.Resize(ImageSize, ImageSize, KnownResamplers.Bicubic));
        return vision.Run(LocalImageTensor.Create(resized, ImageSize, useBgr: false), [1, 3, ImageSize, ImageSize],
            ReadVector, cancellationToken);
    }

    /// <summary>Canonicalizes the query and leaves room for the end token, which also serves as padding.</summary>
    internal Vector EncodeText(string query, CancellationToken cancellationToken)
    {
        var ids = tokenizer.EncodeToIds(query);
        var input = new long[TokenCount];
        Array.Fill(input, EndOrPadToken);
        for (var i = 0; i < Math.Min(ids.Count, TokenCount - 1); i++)
        {
            input[i] = ids[i];
        }
        return text.Run(input, [1, TokenCount], ReadVector, cancellationToken);
    }

    /// <summary>Rejects invalid embeddings before they reach the cosine index.</summary>
    private static Vector ReadVector(OrtValue output)
    {
        var values = output.GetTensorDataAsSpan<float>().ToArray();
        if (values.Length != VioletDbContext.LocalSiglipVectorDimensions || !Array.TrueForAll(values, float.IsFinite) ||
            Array.TrueForAll(values, static value => value == 0))
        {
            throw new InvalidDataException("SigLIP did not return a finite, nonzero 768-dimensional vector.");
        }
        return new Vector(values);
    }
}
