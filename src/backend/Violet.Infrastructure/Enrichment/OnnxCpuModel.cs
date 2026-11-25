using Microsoft.ML.OnnxRuntime;

namespace Violet.Infrastructure.Enrichment;

/// <summary>Runs one input and one output on the default ONNX CPU execution provider.</summary>
internal sealed class OnnxCpuModel(InferenceSession session) : IDisposable
{
    private readonly string inputName = session.InputNames.Single();

    /// <summary>Reads string metadata embedded in the model graph.</summary>
    internal IReadOnlyDictionary<string, string> Metadata => session.ModelMetadata.CustomMetadataMap;

    /// <summary>Opens a graph with at most two ONNX threads and no idle spinning.</summary>
    internal static OnnxCpuModel Open(string path)
    {
        using var options = new SessionOptions
        {
            IntraOpNumThreads = Math.Min(2, Environment.ProcessorCount),
            InterOpNumThreads = 1,
        };
        options.AddSessionConfigEntry("session.intra_op.allow_spinning", "0");
        return new OnnxCpuModel(new InferenceSession(path, options));
    }

    /// <summary>Reads the output while ONNX owns its buffer. Cancellation terminates the native run.</summary>
    internal TResult Run<T, TResult>(T[] input, long[] shape, Func<OrtValue, TResult> readOutput, CancellationToken cancellationToken)
        where T : unmanaged
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var value = OrtValue.CreateTensorValueFromMemory(input, shape);
        using var options = new RunOptions();
        using var stop = cancellationToken.UnsafeRegister(static state => ((RunOptions)state!).Terminate = true, options);
        try
        {
            using var result = session.Run(options, [inputName], [value], session.OutputNames);
            cancellationToken.ThrowIfCancellationRequested();
            return readOutput(result.Single());
        }
        catch (OnnxRuntimeException) when (cancellationToken.IsCancellationRequested)
        {
            throw new OperationCanceledException(cancellationToken);
        }
    }

    /// <inheritdoc />
    public void Dispose() => session.Dispose();
}
