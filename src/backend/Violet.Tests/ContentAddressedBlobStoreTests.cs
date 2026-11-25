using System.Security.Cryptography;
using System.Text;
using Violet.Infrastructure.BlobStorage;
using Xunit;

namespace Violet.Tests;

/// <summary>Tests the on-disk layout, publication, and verification of blobs.</summary>
public sealed class ContentAddressedBlobStoreTests
{
    /// <summary>Concurrent writers publish one complete file and agree on its digest.</summary>
    [Fact]
    public async Task DuplicateWritesUseOneShardedFile()
    {
        using var directory = new TestBlobDirectory();
        var bytes = RandomNumberGenerator.GetBytes(192 * 1024);
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var cancellationToken = TestContext.Current.CancellationToken;
        var writes = Enumerable.Range(0, 8).Select(async _ =>
        {
            using var source = new MemoryStream(bytes);
            return await directory.OpenStore().WriteAsync(source, cancellationToken: cancellationToken);
        });

        Assert.All(await Task.WhenAll(writes), digest => Assert.Equal(sha256, digest));
        var path = Assert.Single(Directory.GetFiles(directory.Path, "*", SearchOption.AllDirectories));
        Assert.Equal(Path.Combine(sha256[..2], sha256[2..4], sha256), Path.GetRelativePath(directory.Path, path));
        using var copy = new MemoryStream();
        await directory.OpenStore().CopyToAsync(sha256, copy, cancellationToken: cancellationToken);
        Assert.Equal(bytes, copy.ToArray());
    }

    /// <summary>Snapshots round-trip as the bytes named by their uncompressed SHA-256.</summary>
    [Fact]
    public async Task HtmlSnapshotsAreDeduplicatedAsZstandardFrames()
    {
        using var directory = new TestBlobDirectory();
        var store = directory.OpenStore();
        var bytes = Encoding.UTF8.GetBytes("<!doctype html><article>" + string.Concat(Enumerable.Repeat("<p>Archived article ✿</p>", 8000)) + "</article>");
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var cancellationToken = TestContext.Current.CancellationToken;
        using var source = new MemoryStream(bytes);
        Assert.Equal(sha256, await store.WriteAsync(source, BlobEncoding.ZstandardHtml, sha256, cancellationToken));
        source.Position = 0;
        Assert.Equal(sha256, await store.WriteAsync(source, BlobEncoding.ZstandardHtml, cancellationToken: cancellationToken));

        var path = Assert.Single(Directory.GetFiles(directory.Path, "*", SearchOption.AllDirectories));
        Assert.Equal(Path.Combine(sha256[..2], sha256[2..4], sha256 + ".html.zst"), Path.GetRelativePath(directory.Path, path));
        var encoded = await File.ReadAllBytesAsync(path, cancellationToken);
        Assert.Equal(new byte[] { 0x28, 0xb5, 0x2f, 0xfd }, encoded[..4]);
        Assert.True(encoded.Length < bytes.Length);
        Assert.NotEqual(sha256, Convert.ToHexStringLower(SHA256.HashData(encoded)));
        using var decoded = new MemoryStream();
        await store.CopyToAsync(sha256, decoded, BlobEncoding.ZstandardHtml, cancellationToken);
        Assert.Equal(bytes, decoded.ToArray());
    }

    /// <summary>A read limit applies to the decoded bytes, not the smaller compressed file.</summary>
    [Fact]
    public async Task BoundedCopyRejectsSnapshotsOverTheDecodedLimit()
    {
        using var directory = new TestBlobDirectory();
        var store = directory.OpenStore();
        var cancellationToken = TestContext.Current.CancellationToken;
        var bytes = Encoding.UTF8.GetBytes(new string('a', 1024));
        using var source = new MemoryStream(bytes);
        var digest = await store.WriteAsync(source, BlobEncoding.ZstandardHtml, cancellationToken: cancellationToken);

        using var bounded = new MemoryStream();
        await Assert.ThrowsAsync<InvalidDataException>(() => store.CopyToAsync(digest, bounded,
            BlobEncoding.ZstandardHtml, bytes.Length - 1, cancellationToken));
        Assert.True(bounded.Length < bytes.Length);
        using var exact = new MemoryStream();
        await store.CopyToAsync(digest, exact, BlobEncoding.ZstandardHtml, bytes.Length, cancellationToken);
        Assert.Equal(bytes, exact.ToArray());
    }

    /// <summary>A digest mismatch leaves no published or temporary file.</summary>
    [Fact]
    public async Task RejectsUnexpectedDigestWithoutPublishing()
    {
        using var directory = new TestBlobDirectory();
        using var source = new MemoryStream("original bytes"u8.ToArray());
        await Assert.ThrowsAsync<InvalidDataException>(() => directory.OpenStore().WriteAsync(source,
            expectedSha256: new string('0', 64), cancellationToken: TestContext.Current.CancellationToken));
        Assert.Empty(Directory.GetFiles(directory.Path, "*", SearchOption.AllDirectories));
    }

    /// <summary>A paused write is invisible at its final name and leaves no file when canceled.</summary>
    [Fact(Timeout = 10000)]
    public async Task CanceledWriteDoesNotPublishPartialContent()
    {
        using var directory = new TestBlobDirectory();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var source = new PausedStream();
        var store = directory.OpenStore();
        var digest = Convert.ToHexStringLower(SHA256.HashData(new byte[1]));
        var write = store.WriteAsync(source, expectedSha256: digest, cancellationToken: cancellation.Token);
        try
        {
            await source.Paused.Task.WaitAsync(TestContext.Current.CancellationToken);
            Assert.False(File.Exists(Path.Combine(directory.Path, digest[..2], digest[2..4], digest)));
        }
        finally
        {
            await cancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => write);
        }

        Assert.Empty(Directory.GetFiles(directory.Path, "*", SearchOption.AllDirectories));
    }

    /// <summary>Reusing a path with different valid Zstandard bytes fails digest verification on reads and deduplicated writes.</summary>
    [Fact]
    public async Task ReadsAndDuplicateWritesRejectCorruptSnapshot()
    {
        using var directory = new TestBlobDirectory();
        var store = directory.OpenStore();
        var cancellationToken = TestContext.Current.CancellationToken;
        using var original = new MemoryStream("<p>Original</p>"u8.ToArray());
        using var replacement = new MemoryStream("<p>Replacement</p>"u8.ToArray());
        var digest = await store.WriteAsync(original, BlobEncoding.ZstandardHtml, cancellationToken: cancellationToken);
        var replacementDigest = await store.WriteAsync(replacement, BlobEncoding.ZstandardHtml, cancellationToken: cancellationToken);
        File.Copy(Path.Combine(directory.Path, replacementDigest[..2], replacementDigest[2..4], replacementDigest + ".html.zst"),
            Path.Combine(directory.Path, digest[..2], digest[2..4], digest + ".html.zst"), overwrite: true);

        await Assert.ThrowsAsync<InvalidDataException>(() => store.VerifyAsync(digest, BlobEncoding.ZstandardHtml, cancellationToken));
        original.Position = 0;
        await Assert.ThrowsAsync<InvalidDataException>(() => store.WriteAsync(original, BlobEncoding.ZstandardHtml, digest, cancellationToken));
    }

    /// <summary>Invalid digests cannot reach the filesystem.</summary>
    [Theory]
    [InlineData("../../escape")]
    [InlineData("AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    public async Task RejectsInvalidSha256(string digest)
    {
        using var directory = new TestBlobDirectory();
        await Assert.ThrowsAsync<ArgumentException>(() => directory.OpenStore().VerifyAsync(digest,
            cancellationToken: TestContext.Current.CancellationToken));
    }

    /// <summary>Returns one byte, then waits for cancellation on the next read.</summary>
    private sealed class PausedStream() : MemoryStream(new byte[1])
    {
        /// <summary>Signals when the store has consumed the first byte.</summary>
        public TaskCompletionSource Paused { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <inheritdoc />
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position == 0)
            {
                return await base.ReadAsync(buffer, cancellationToken);
            }

            Paused.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return 0;
        }
    }
}
