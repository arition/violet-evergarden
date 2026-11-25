using System.Buffers;
using System.Security.Cryptography;
using ZstdSharp;

namespace Violet.Infrastructure.BlobStorage;

/// <summary>How the store encodes the bytes on disk. The SHA-256 always identifies the original bytes.</summary>
public enum BlobEncoding
{
    /// <summary>Store media bytes as received, including WebP thumbnails and visual snapshots.</summary>
    Raw,

    /// <summary>Store a single-file HTML snapshot in a Zstandard frame.</summary>
    ZstandardHtml,
}

/// <summary>Stores immutable blobs under a trusted, single-filesystem root.</summary>
public sealed class ContentAddressedBlobStore(string rootPath)
{
    private const int CopyBufferBytes = 64 * 1024;
    private const int FileStreamBufferBytes = 4096;
    private static readonly SearchValues<char> LowerHex = SearchValues.Create("0123456789abcdef");

    private readonly string root = Path.GetFullPath(rootPath);

    /// <summary>Publishes a complete blob and returns the lowercase SHA-256 of the uncompressed bytes.</summary>
    /// <remarks>When writing a database reference, acquire the lock for the expected digest before calling this method.</remarks>
    public async Task<string> WriteAsync(Stream content, BlobEncoding encoding = BlobEncoding.Raw,
        string? expectedSha256 = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        if (expectedSha256 is not null)
        {
            ValidateSha256(expectedSha256);
        }

        var suffix = GetSuffix(encoding);
        cancellationToken.ThrowIfCancellationRequested();
        Directory.CreateDirectory(root);
        var temporaryPath = Path.Combine(root, $".write-{Guid.NewGuid():N}.tmp");
        var file = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, FileStreamBufferBytes, FileOptions.Asynchronous);
        try
        {
            string sha256;
            await using (file)
            {
                if (encoding == BlobEncoding.ZstandardHtml)
                {
                    // Disposing the compressor finishes the frame before the file is flushed and published.
                    await using var compressed = new CompressionStream(file, leaveOpen: true);
                    sha256 = await CopyAndHashAsync(content, compressed, long.MaxValue, cancellationToken);
                }
                else
                {
                    sha256 = await CopyAndHashAsync(content, file, long.MaxValue, cancellationToken);
                }

                if (expectedSha256 is not null && expectedSha256 != sha256)
                {
                    throw new InvalidDataException($"Expected SHA-256 {expectedSha256}, got {sha256}.");
                }

                file.Flush(flushToDisk: true);
            }

            cancellationToken.ThrowIfCancellationRequested();
            var path = GetPath(sha256, suffix);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            try
            {
                File.Move(temporaryPath, path, overwrite: false);
            }
            catch (IOException) when (File.Exists(path))
            {
                // Another writer may have won the move. Verify its bytes before reporting success.
                await VerifyAsync(sha256, encoding, cancellationToken);
            }

            return sha256;
        }
        finally
        {
            File.Delete(temporaryPath);
        }
    }

    /// <summary>Copies the original bytes to a destination and verifies their SHA-256 before returning.</summary>
    /// <remarks>The destination may receive partial or corrupt data on failure. Use a disposable destination until verification succeeds.</remarks>
    public Task CopyToAsync(string sha256, Stream destination, BlobEncoding encoding = BlobEncoding.Raw,
        CancellationToken cancellationToken = default) => CopyToAsync(sha256, destination, encoding, long.MaxValue, cancellationToken);

    /// <summary>Verifies and copies a blob without writing more than the given number of decoded bytes.</summary>
    /// <remarks>Discard the destination on failure, even if the bytes written are within the limit.</remarks>
    public async Task CopyToAsync(string sha256, Stream destination, BlobEncoding encoding, long maxBytes,
        CancellationToken cancellationToken)
    {
        ValidateSha256(sha256);
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentOutOfRangeException.ThrowIfNegative(maxBytes);
        var path = GetPath(sha256, GetSuffix(encoding));
        await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, FileStreamBufferBytes,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        string actualSha256;
        if (encoding == BlobEncoding.ZstandardHtml)
        {
            if (file.Length == 0)
            {
                throw new InvalidDataException($"Blob {sha256} has no Zstandard frame.");
            }

            await using var decompressed = new DecompressionStream(file, leaveOpen: true);
            actualSha256 = await CopyAndHashAsync(decompressed, destination, maxBytes, cancellationToken);
        }
        else
        {
            actualSha256 = await CopyAndHashAsync(file, destination, maxBytes, cancellationToken);
        }

        if (actualSha256 != sha256)
        {
            throw new InvalidDataException($"Blob {sha256} contains bytes with SHA-256 {actualSha256}.");
        }
    }

    /// <summary>Checks that a blob exists with the expected encoding and content hash.</summary>
    public Task VerifyAsync(string sha256, BlobEncoding encoding = BlobEncoding.Raw, CancellationToken cancellationToken = default) =>
        CopyToAsync(sha256, Stream.Null, encoding, cancellationToken);

    /// <summary>Removes both encodings of an unreferenced digest while the database reference lock is held.</summary>
    internal void Delete(string sha256)
    {
        ValidateSha256(sha256);
        DeleteIfPresent(GetPath(sha256, GetSuffix(BlobEncoding.Raw)));
        DeleteIfPresent(GetPath(sha256, GetSuffix(BlobEncoding.ZstandardHtml)));
    }

    /// <summary>Rejects digests that are not lowercase SHA-256 hex before using them in paths or locks.</summary>
    internal static void ValidateSha256(string sha256)
    {
        ArgumentNullException.ThrowIfNull(sha256);
        if (sha256.Length != 64 || sha256.AsSpan().ContainsAnyExcept(LowerHex))
        {
            throw new ArgumentException("Expected a lowercase 64-character SHA-256 hex digest.", nameof(sha256));
        }
    }

    /// <summary>Builds the sharded path for a validated digest.</summary>
    private string GetPath(string sha256, string suffix) => Path.Combine(root, sha256[..2], sha256[2..4], sha256 + suffix);

    /// <summary>Resolves the suffix for the on-disk encoding.</summary>
    private static string GetSuffix(BlobEncoding encoding) => encoding switch
    {
        BlobEncoding.Raw => "",
        BlobEncoding.ZstandardHtml => ".html.zst",
        _ => throw new ArgumentOutOfRangeException(nameof(encoding)),
    };

    /// <summary>Copies a stream while hashing the same bytes, using bounded memory.</summary>
    private static async Task<string> CopyAndHashAsync(Stream source, Stream destination, long maxBytes, CancellationToken cancellationToken)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(CopyBufferBytes);
        try
        {
            int bytesRead;
            while ((bytesRead = await source.ReadAsync(buffer.AsMemory(), cancellationToken)) != 0)
            {
                if (bytesRead > maxBytes)
                {
                    throw new InvalidDataException("The blob exceeds the decoded size limit.");
                }
                maxBytes -= bytesRead;
                hash.AppendData(buffer, 0, bytesRead);
                await destination.WriteAsync(buffer.AsMemory(0, bytesRead), cancellationToken);
            }

            return Convert.ToHexStringLower(hash.GetHashAndReset());
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    /// <summary>Deletes a file if its shard exists, while leaving other I/O failures visible.</summary>
    private static void DeleteIfPresent(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (DirectoryNotFoundException)
        {
            // Missing shards and already-deleted files are safe to retry.
        }
    }
}
