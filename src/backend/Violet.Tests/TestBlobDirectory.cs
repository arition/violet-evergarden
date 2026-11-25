using Violet.Infrastructure.BlobStorage;

namespace Violet.Tests;

/// <summary>Gives each filesystem test its own blob root.</summary>
internal sealed class TestBlobDirectory : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("violet-blobs-");

    /// <summary>The absolute path to the temporary blob root.</summary>
    public string Path => directory.FullName;

    /// <summary>Creates a store against this test's blob root.</summary>
    public ContentAddressedBlobStore OpenStore() => new(Path);

    /// <inheritdoc />
    public void Dispose() => directory.Delete(recursive: true);
}
