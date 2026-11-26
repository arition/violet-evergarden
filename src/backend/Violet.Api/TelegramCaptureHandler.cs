using Microsoft.EntityFrameworkCore;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using Telegram.Bot.Types.ReplyMarkups;
using Violet.Infrastructure.Ingestion;
using Violet.Infrastructure.Persistence;
using Violet.Infrastructure.UrlCapture;

namespace Violet.Api;

/// <summary>Saves supported messages from the private owner chat and links to the committed capture.</summary>
internal sealed class TelegramCaptureHandler(BareUrlCaptureService urls, CaptureService images, VioletDbContext db,
    OwnerAuthAccess access, SignedResourceLinks links) : ITelegramUpdateHandler
{
    private const int CaptureTimeoutSeconds = 30;

    /// <inheritdoc />
    public async Task HandleMessageAsync(Message message, TelegramCaptureTransport transport, CancellationToken cancellationToken)
    {
        var text = message.Text ?? message.Caption;
        if (text.AsSpan().TrimStart().StartsWith("/", StringComparison.Ordinal))
        {
            return;
        }
        // A forwarded post carries the URL or media on the message itself. The forward origin is never an authorization input.
        var image = SelectImageUpload(message);
        var url = image is null ? ExtractFirstUrl(text, message.Text is null ? message.CaptionEntities : message.Entities) : null;
        if (image is null && url is null)
        {
            return;
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(CaptureTimeoutSeconds));
        CaptureResult saved;
        try
        {
            if (image is not null)
            {
                var bytes = await transport.DownloadAsync(image.FileId, image.DeclaredByteSize, deadline.Token);
                saved = await images.SaveUploadedImageAsync(bytes, image.MimeType, deadline.Token);
            }
            else
            {
                saved = await urls.SaveAsync(url, deadline.Token);
            }
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested && exception is
            (CaptureRejectedException or UrlCaptureException or ApiRequestException or RequestException or HttpRequestException or
                InvalidDataException or IOException or OperationCanceledException))
        {
            await transport.ReplyAsync(message, "Could not save to Vault.", [], cancellationToken);
            return;
        }

        var buttons = await BuildConfirmationButtonsAsync(saved.Id, url, cancellationToken);
        await transport.ReplyAsync(message, "Saved to Vault.", buttons, cancellationToken);
    }

    /// <inheritdoc />
    public Task HandleCallbackAsync(CallbackQuery callback, CancellationToken cancellationToken) => Task.CompletedTask;

    /// <summary>Builds confirmation URL buttons for the saved webpage or image when link signing is available.</summary>
    private async Task<List<InlineKeyboardButton>> BuildConfirmationButtonsAsync(Guid itemId, string? capturedUrl,
        CancellationToken cancellationToken)
    {
        var buttons = new List<InlineKeyboardButton>(2);
        if (capturedUrl is not null)
        {
            // The bare URL service has already accepted this exact URL under the public destination policy.
            buttons.Add(InlineKeyboardButton.WithUrl("Open Original", new Uri(capturedUrl).AbsoluteUri));
            AddSignedButton(buttons, "View Snapshot", SignedResourceKind.Snapshot, itemId);
        }
        else if (access.Origin is not null && links.IsConfigured &&
            await db.Items.Where(item => item.Id == itemId).Select(item => item.PrimaryAssetId).SingleOrDefaultAsync(cancellationToken) is { } assetId)
        {
            AddSignedButton(buttons, "View Image", SignedResourceKind.Media, assetId);
        }
        return buttons;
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

    /// <summary>Selects the original image document or the largest Telegram photo variant.</summary>
    private static ImageUploadCandidate? SelectImageUpload(Message message)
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
        return photo is null ? null : new ImageUploadCandidate(photo.FileId, photo.FileSize, null);
    }

    /// <summary>Resolves a signed resource path against the configured HTTPS owner origin only.</summary>
    private void AddSignedButton(List<InlineKeyboardButton> buttons, string label, SignedResourceKind kind, Guid id)
    {
        if (access.Origin is { } origin && links.CreateUrl(kind, id) is { } path)
        {
            buttons.Add(InlineKeyboardButton.WithUrl(label, new Uri(origin, path).AbsoluteUri));
        }
    }

    /// <summary>Identifies a Telegram image file and optional metadata before downloading its bytes.</summary>
    private sealed record ImageUploadCandidate(string FileId, long? DeclaredByteSize, string? MimeType);
}
