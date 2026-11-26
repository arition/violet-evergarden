using Telegram.Bot.Types;

namespace Violet.Api;

/// <summary>A downloadable raster sent by Telegram, with its optional type and size claims.</summary>
internal sealed record TelegramImageFile(string FileId, long? DeclaredByteSize, string? MimeType)
{
    /// <summary>Selects the original document or the largest Telegram photo variant.</summary>
    internal static TelegramImageFile? Select(Message message)
    {
        if (message.Document is { FileId.Length: > 0 } document)
        {
            var mimeType = document.MimeType?.ToLowerInvariant();
            return mimeType switch
            {
                "image/jpeg" or "image/png" or "image/webp" or "image/gif" => new(document.FileId, document.FileSize, mimeType),
                null or "application/octet-stream" => new(document.FileId, document.FileSize, null),
                _ => null,
            };
        }
        var photo = message.Photo?.Where(size => size is { FileId.Length: > 0, Width: > 0, Height: > 0 })
            .MaxBy(size => ((long)size.Width * size.Height, size.FileSize));
        return photo is null ? null : new(photo.FileId, photo.FileSize, null);
    }
}
