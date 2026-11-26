using Microsoft.Net.Http.Headers;

namespace Violet.Api;

/// <summary>Whether a raw image body was read completely and within its limit.</summary>
internal enum RawImageReadStatus
{
    Complete,
    TooLarge,
    Incomplete,
}

/// <summary>A raw image body held in memory. <see cref="Bytes" /> is set only when the read completed.</summary>
internal readonly record struct RawImageRead(RawImageReadStatus Status, byte[]? Bytes = null, int Length = 0);

/// <summary>Reads one raw JPEG, PNG, WebP, or GIF request body without form buffering, temporary files, or external requests.</summary>
internal static class RawImageBody
{
    /// <summary>Returns the declared type in lowercase, or null for another type or any <c>Content-Encoding</c>.</summary>
    internal static string? ReadMimeType(HttpRequest request)
    {
        if (!MediaTypeHeaderValue.TryParse(request.ContentType, out var contentType) || contentType.MediaType.Value is not { } mediaType ||
            request.Headers.ContentEncoding.Count != 0)
        {
            return null;
        }
        var mimeType = mediaType.ToLowerInvariant();
        return mimeType is "image/jpeg" or "image/png" or "image/webp" or "image/gif" ? mimeType : null;
    }

    /// <summary>Reads at most <paramref name="maxBytes" />, reporting an empty, truncated, or oversized body without keeping it.</summary>
    internal static async Task<RawImageRead> ReadAsync(HttpRequest request, int maxBytes, CancellationToken cancellationToken)
    {
        if (request.ContentLength > maxBytes)
        {
            return new RawImageRead(RawImageReadStatus.TooLarge);
        }
        try
        {
            // Reserve one extra byte for a body with no declared length so an exact-limit upload can pass.
            var buffer = new byte[request.ContentLength is { } declaredLength ? (int)declaredLength : maxBytes + 1];
            var byteCount = await request.Body.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken);
            if (byteCount > maxBytes)
            {
                return new RawImageRead(RawImageReadStatus.TooLarge);
            }
            return byteCount == 0 || request.ContentLength is { } expectedLength && byteCount != expectedLength
                ? new RawImageRead(RawImageReadStatus.Incomplete) : new RawImageRead(RawImageReadStatus.Complete, buffer, byteCount);
        }
        catch (BadHttpRequestException exception) when (exception.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return new RawImageRead(RawImageReadStatus.TooLarge);
        }
        catch (BadHttpRequestException exception) when (exception.StatusCode == StatusCodes.Status400BadRequest)
        {
            return new RawImageRead(RawImageReadStatus.Incomplete);
        }
    }
}
