using System.Net;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.ReplyMarkups;
using Violet.Infrastructure.Ingestion;

namespace Violet.Api;

/// <summary>Uses the poller's configured connection to fetch originals and reply to the authorized chat.</summary>
internal sealed class TelegramCaptureTransport(HttpClient http, TelegramBotClient bot, TelegramBotClientOptions options)
{
    private const int MaxFileBytes = CaptureService.MaxImageBytes;
    private const int MaxFilePathChars = 1024;
    private const int ReadChunkBytes = 64 * 1024;

    /// <summary>Downloads one file without trusting Telegram's advertised byte count or following redirects.</summary>
    internal async Task<byte[]> DownloadAsync(string fileId, long? declaredByteSize, CancellationToken cancellationToken)
    {
        if (declaredByteSize is <= 0 or > MaxFileBytes)
        {
            throw InvalidDownload();
        }

        var file = await bot.GetFile(fileId, cancellationToken);
        if (file.FileSize is <= 0 or > MaxFileBytes || !IsSafeFilePath(file.FilePath))
        {
            throw InvalidDownload();
        }

        // Only getFile can supply a path, and the allowed segments keep it under the fixed Bot API file endpoint.
        using var response = await http.GetAsync($"{options.BaseFileUrl}/{file.FilePath}", HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        var headers = response.Content.Headers;
        var expectedBytes = headers.ContentLength ?? file.FileSize ?? declaredByteSize;
        if (response.StatusCode != HttpStatusCode.OK || expectedBytes is <= 0 or > MaxFileBytes ||
            (file.FileSize is not null && file.FileSize != expectedBytes) || (declaredByteSize is not null && declaredByteSize != expectedBytes) ||
            headers.ContentEncoding.Any(encoding => !encoding.Equals("identity", StringComparison.OrdinalIgnoreCase)))
        {
            throw InvalidDownload();
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await ReadBoundedFileAsync(stream, expectedBytes, cancellationToken);
    }

    /// <summary>Replies to the incoming message without generating previews of shared links.</summary>
    internal Task ReplyAsync(Message message, string text, List<InlineKeyboardButton> buttons, CancellationToken cancellationToken) =>
        bot.SendMessage(message.Chat.Id, text,
            replyParameters: new ReplyParameters { MessageId = message.Id, AllowSendingWithoutReply = true },
            replyMarkup: buttons.Count == 0 ? null : new InlineKeyboardMarkup([buttons]),
            linkPreviewOptions: new LinkPreviewOptions { IsDisabled = true }, cancellationToken: cancellationToken);

    /// <summary>Accepts relative Bot API file paths whose segments contain only safe filename characters.</summary>
    private static bool IsSafeFilePath(string? path)
    {
        if (path is not { Length: > 0 and <= MaxFilePathChars })
        {
            return false;
        }
        foreach (var range in path.AsSpan().Split('/'))
        {
            var segment = path.AsSpan()[range];
            if (segment.IsEmpty || segment is "." or "..")
            {
                return false;
            }
            foreach (var character in segment)
            {
                if (!char.IsAsciiLetterOrDigit(character) && character is not ('-' or '_' or '.'))
                {
                    return false;
                }
            }
        }
        return true;
    }

    /// <summary>Reads at most the capture limit plus one byte without preallocating 16 MiB when no length is advertised.</summary>
    private static async Task<byte[]> ReadBoundedFileAsync(Stream stream, long? expectedBytes, CancellationToken cancellationToken)
    {
        if (expectedBytes is { } exactBytes)
        {
            var buffer = new byte[(int)exactBytes + 1];
            var totalRead = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken);
            if (totalRead != exactBytes)
            {
                throw InvalidDownload();
            }
            return buffer[..(int)exactBytes];
        }

        using var bytes = new MemoryStream();
        var chunk = new byte[ReadChunkBytes];
        int bytesRead;
        while ((bytesRead = await stream.ReadAsync(chunk.AsMemory(0, (int)Math.Min(chunk.Length, MaxFileBytes - bytes.Length + 1)), cancellationToken)) != 0)
        {
            if (bytes.Length + bytesRead > MaxFileBytes)
            {
                throw InvalidDownload();
            }
            bytes.Write(chunk, 0, bytesRead);
        }
        if (bytes.Length == 0)
        {
            throw InvalidDownload();
        }
        return bytes.ToArray();
    }

    /// <summary>Rejects incomplete or unsupported downloads without including the token or the file path.</summary>
    private static InvalidDataException InvalidDownload() => new("Telegram did not return a complete file within the capture limit.");
}
