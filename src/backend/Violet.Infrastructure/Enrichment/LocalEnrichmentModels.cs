using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.Tokenizers;
using Pgvector;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;

namespace Violet.Infrastructure.Enrichment;

/// <summary>Owns the verified model sessions and shares one CPU inference slot between indexing and queries.</summary>
public sealed class LocalEnrichmentModels(string? directory, ILogger<LocalEnrichmentModels> logger) : IDisposable
{
    private readonly Lazy<ModelSet?> models = new(() => Load(directory, logger));
    private readonly SemaphoreSlim inferenceSlot = new(1, 1);

    /// <summary>Initializes the sessions once per process, before the worker claims jobs.</summary>
    internal bool IsReady => models.Value is not null;

    /// <summary>Extracts text and a visual embedding without making a network request.</summary>
    internal Task<(string OcrText, Vector Embedding)> EnrichAsync(Image<Rgba32> image, CancellationToken cancellationToken) =>
        RunSerializedAsync(loaded =>
            (loaded.Ocr.ExtractText(image, cancellationToken), loaded.Siglip.EncodeImage(image, cancellationToken)), cancellationToken);

    /// <summary>Encodes a query with the text tower paired with the indexing model.</summary>
    internal Task<Vector> EncodeQueryAsync(string query, CancellationToken cancellationToken) =>
        RunSerializedAsync(loaded => loaded.Siglip.EncodeText(query, cancellationToken), cancellationToken);

    /// <summary>Encodes a hybrid query only if the verified sessions and their shared CPU slot are ready.</summary>
    internal Vector? TryEncodeQuery(string query, CancellationToken cancellationToken) =>
        TryEncode(siglip => siglip.EncodeText(query, cancellationToken), cancellationToken);

    /// <summary>Uses the indexing vision tower without waiting for a busy inference slot.</summary>
    internal Vector? TryEncodeImage(Image<Rgba32> image, CancellationToken cancellationToken) =>
        TryEncode(siglip => siglip.EncodeImage(image, cancellationToken), cancellationToken);

    /// <summary>Shares the ready SigLIP sessions without loading models on the request path.</summary>
    private Vector? TryEncode(Func<Siglip, Vector> encode, CancellationToken cancellationToken)
    {
        if (!models.IsValueCreated || models.Value is not { } loaded || !inferenceSlot.Wait(0, cancellationToken))
        {
            return null;
        }
        try
        {
            return encode(loaded.Siglip);
        }
        finally
        {
            inferenceSlot.Release();
        }
    }

    /// <summary>Runs one local inference operation at a time and fails cleanly when models are unavailable.</summary>
    private async Task<TResult> RunSerializedAsync<TResult>(Func<ModelSet, TResult> action, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var loaded = models.Value ?? throw new InvalidOperationException("Local enrichment models are unavailable.");
        await inferenceSlot.WaitAsync(cancellationToken);
        try
        {
            return action(loaded);
        }
        finally
        {
            inferenceSlot.Release();
        }
    }

    /// <summary>Loads only the pinned graphs and tokenizer. Restart after repairing the model directory.</summary>
    private static ModelSet? Load(string? directory, ILogger<LocalEnrichmentModels> logger)
    {
        if (string.IsNullOrWhiteSpace(directory))
        {
            return null;
        }
        if (!Path.IsPathFullyQualified(directory))
        {
            logger.LogWarning("Local enrichment is paused. Set LocalEnrichment:ModelDirectory to an absolute path.");
            return null;
        }

        var sessions = new List<OnnxCpuModel>(4);
        var isLoaded = false;
        try
        {
            using var vocabulary = OpenVerified(directory, "tokenizer.json", "c6e405cb7c670d56636a9402c81023a55bc6c3c53d89cf02b92f5c5005bfe920");
            var tokenizer = SentencePieceTokenizer.CreateFromTokenizerJson(vocabulary, addBeginningOfSentence: false);
            OrtEnv.Instance().DisableTelemetryEvents();
            var detector = LoadSession("rapidocr-det-int8.onnx", "3b6b25a39dce1b52e1bbc42d0bf1f21b26c4d0a30e0c64f9f23835536002908a");
            var recognizer = LoadSession("rapidocr-rec-int8.onnx", "f54c98fab990df42384670c8e3eef1750021245d14982658dfc79673a00d2d19");
            var vision = LoadSession("siglip-vision-int8.onnx", "9c092661d657706fc8f7188756072886c3fff3f0bab64ac47bda16d8010b2202");
            var text = LoadSession("siglip-text-int8.onnx", "6d2e552ba8e6c45223799df157eaff90476a67b52b3bd4e2cdd916f0b7d7a6dc");
            var result = new ModelSet(new RapidOcr(detector, recognizer), new Siglip(vision, text, tokenizer), sessions);
            isLoaded = true;
            return result;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException or
            ArgumentException or OnnxRuntimeException or NotSupportedException or DllNotFoundException or TypeInitializationException or BadImageFormatException)
        {
            logger.LogWarning("Local enrichment is paused; no jobs were claimed. Verify the model directory and restart ({ErrorType}: {Detail}).",
                exception.GetType().Name, exception.Message);
            return null;
        }
        finally
        {
            if (!isLoaded)
            {
                foreach (var session in sessions)
                {
                    session.Dispose();
                }
            }
        }

        OnnxCpuModel LoadSession(string fileName, string expectedSha256)
        {
            using var verified = OpenVerified(directory, fileName, expectedSha256);
            var session = OnnxCpuModel.Open(verified.Name);
            sessions.Add(session);
            return session;
        }
    }

    /// <summary>Checks exact artifact identity so incompatible models cannot mix vector spaces in PostgreSQL.</summary>
    private static FileStream OpenVerified(string directory, string fileName, string expectedSha256)
    {
        var file = File.OpenRead(Path.Combine(directory, fileName));
        try
        {
            if (Convert.ToHexStringLower(SHA256.HashData(file)) != expectedSha256)
            {
                throw new InvalidDataException($"The SHA-256 of {fileName} does not match the supported model set.");
            }
            file.Position = 0;
            return file;
        }
        catch
        {
            file.Dispose();
            throw;
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (models.IsValueCreated && models.Value is { } loaded)
        {
            foreach (var session in loaded.Sessions)
            {
                session.Dispose();
            }
        }
        inferenceSlot.Dispose();
    }

    /// <summary>A matched set with a single owner for its native sessions.</summary>
    private sealed record ModelSet(RapidOcr Ocr, Siglip Siglip, IReadOnlyList<OnnxCpuModel> Sessions);
}
