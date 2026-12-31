using System.Net;
using System.Security.Cryptography;
using System.Text;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.ReplyMarkups;

namespace Violet.Api;

/// <summary>Uses the poller's configured connection to download files, send replies, and answer callbacks in the owner chat.</summary>
internal sealed class TelegramBotTransport(HttpClient http, TelegramBotClient bot, TelegramBotClientOptions options)
{
    private const int MaxFileIdChars = 1024;
    private const int MaxFilePathChars = 1024;
    private const int ReadChunkBytes = 64 * 1024;

    /// <summary>Identifies a delivery across restarts. Telegram assigns message IDs within a chat, not globally.</summary>
    internal Guid CaptureId(Message message)
    {
        var key = FormattableString.Invariant($"telegram:{options.BotId}:{message.Chat.Id}:{message.Id}");
        return new Guid(SHA256.HashData(Encoding.UTF8.GetBytes(key)).AsSpan(0, 16));
    }

    /// <summary>Checks that the reply or callback references a message from this bot.</summary>
    internal bool IsBotMessage(Message message) => message is { Id: > 0, SenderChat: null, SenderBusinessBot: null, From: { IsBot: true } from } &&
        from.Id == options.BotId && message.Date > DateTime.UnixEpoch;

    /// <summary>Downloads one file without trusting Telegram's advertised byte count or following redirects.</summary>
    internal async Task<byte[]> DownloadAsync(string fileId, long? declaredByteSize, int maxFileBytes, CancellationToken cancellationToken)
    {
        if (fileId.Length is 0 or > MaxFileIdChars || declaredByteSize is <= 0 || declaredByteSize > maxFileBytes)
        {
            throw InvalidDownload();
        }

        var file = await bot.GetFile(fileId, cancellationToken);
        if (file.FileSize is <= 0 || file.FileSize > maxFileBytes || !IsSafeFilePath(file.FilePath))
        {
            throw InvalidDownload();
        }

        // Only getFile can supply a path, and the allowed segments keep it under the fixed Bot API file endpoint.
        using var response = await http.GetAsync($"{options.BaseFileUrl}/{file.FilePath}", HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        var headers = response.Content.Headers;
        var expectedBytes = headers.ContentLength ?? file.FileSize ?? declaredByteSize;
        if (response.StatusCode != HttpStatusCode.OK || expectedBytes is <= 0 || expectedBytes > maxFileBytes ||
            (file.FileSize is not null && file.FileSize != expectedBytes) || (declaredByteSize is not null && declaredByteSize != expectedBytes) ||
            headers.ContentEncoding.Any(encoding => !encoding.Equals("identity", StringComparison.OrdinalIgnoreCase)))
        {
            throw InvalidDownload();
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        return await ReadBoundedFileAsync(stream, expectedBytes, maxFileBytes, cancellationToken);
    }

    /// <summary>Sends plain text with link previews disabled, so stored text cannot inject markup or remote previews.</summary>
    internal Task<Message> ReplyAsync(Message message, string text, ReplyMarkup? markup, CancellationToken cancellationToken) =>
        bot.SendMessage(message.Chat.Id, text,
            replyParameters: new ReplyParameters { MessageId = message.Id, AllowSendingWithoutReply = true },
            replyMarkup: markup, linkPreviewOptions: new LinkPreviewOptions { IsDisabled = true }, cancellationToken: cancellationToken);

    /// <summary>Dismisses the progress indicator in the client that sent the callback.</summary>
    internal Task AnswerAsync(CallbackQuery callback, string? notice, CancellationToken cancellationToken) =>
        bot.AnswerCallbackQuery(callback.Id, notice, cancellationToken: cancellationToken);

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

    /// <summary>Reads at most the caller's limit plus one byte, without preallocating the maximum for unknown lengths.</summary>
    private static async Task<byte[]> ReadBoundedFileAsync(Stream stream, long? expectedBytes, int maxFileBytes, CancellationToken cancellationToken)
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
        while ((bytesRead = await stream.ReadAsync(chunk.AsMemory(0, (int)Math.Min(chunk.Length, maxFileBytes - bytes.Length + 1)), cancellationToken)) != 0)
        {
            if (bytes.Length + bytesRead > maxFileBytes)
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
    private static InvalidDataException InvalidDownload() => new("Telegram did not return a complete file within the size limit.");
}
