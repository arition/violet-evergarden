using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using Violet.Infrastructure.Ingestion;
using Violet.Infrastructure.UrlCapture;

namespace Violet.Api;

/// <summary>Saves supported messages from the private owner chat and links to the committed capture.</summary>
internal sealed class TelegramCaptureHandler(BareUrlCaptureService urls, CaptureService captures, TelegramItemReplies replies,
    TelegramUpdateAttempt attempt)
{
    private const int CaptureTimeoutSeconds = 30;

    /// <summary>Captures one image or the first URL in a non-command message.</summary>
    internal async Task HandleMessageAsync(Message message, TelegramBotTransport transport, CancellationToken cancellationToken)
    {
        var text = message.Text ?? message.Caption;
        // A forwarded post carries the URL or media on the message itself. The forward origin is never an authorization input.
        var image = TelegramImageFile.Select(message);
        var url = image is null ? ExtractFirstUrl(text, message.Text is null ? message.CaptionEntities : message.Entities) : null;
        if (image is null && url is null)
        {
            return;
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(CaptureTimeoutSeconds));
        var captureId = transport.CaptureId(message);
        attempt.SavingCapture = true;
        // Telegram may redeliver a committed save after the original file or page has disappeared.
        var saved = await captures.FindReceiptAsync(captureId, deadline.Token);
        if (saved is null && image is not null)
        {
            var bytes = await transport.DownloadAsync(image.FileId, image.DeclaredByteSize, CaptureService.MaxImageBytes, deadline.Token);
            saved = await captures.SaveUploadedImageAsync(bytes, image.MimeType, deadline.Token, captureId);
        }
        saved ??= await urls.SaveAsync(url, deadline.Token, captureId);

        // If the rich reply fails, a plain confirmation is enough. Do not repeat the save.
        attempt.SavingCapture = false;
        attempt.Notice = "Saved to Vault.";
        await replies.SendSavedItemAsync(message, saved.Id, url, transport, cancellationToken);
    }

    /// <summary>Uses Telegram's UTF-16 entity offsets for embedded links and accepts a plain URL on its own.</summary>
    private static string? ExtractFirstUrl(string? text, MessageEntity[]? entities)
    {
        if (text is null)
        {
            return null;
        }
        if (entities is not null)
        {
            foreach (var entity in entities)
            {
                if (entity is null || entity.Offset < 0 || entity.Length <= 0 || entity.Offset > text.Length - entity.Length)
                {
                    continue;
                }
                var candidate = entity.Type switch
                {
                    MessageEntityType.Url => text.Substring(entity.Offset, entity.Length),
                    MessageEntityType.TextLink => entity.Url,
                    _ => null,
                };
                if (HasWebScheme(candidate))
                {
                    return candidate;
                }
            }
        }
        var bareUrl = text.Trim();
        return HasWebScheme(bareUrl) && !bareUrl.Any(char.IsWhiteSpace) ? bareUrl : null;
    }

    /// <summary>Leaves URL parsing and destination policy to the bare URL service.</summary>
    private static bool HasWebScheme(string? value) => value is not null &&
        (value.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || value.StartsWith("http://", StringComparison.OrdinalIgnoreCase));
}
