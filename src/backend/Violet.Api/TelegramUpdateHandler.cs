using Telegram.Bot.Types;
using Violet.Infrastructure.Search;

namespace Violet.Api;

/// <summary>Handles help, recall, tag replies, and Vault capture in the owner's private chat.</summary>
internal sealed class TelegramUpdateHandler(TelegramCaptureHandler capture, TelegramItemReplies replies, TelegramItemActions actions,
    HybridSearch hybrid, ImageSearch images, TelegramUpdateAttempt attempt) : ITelegramUpdateHandler
{
    /// <summary>Plain-text capture and recall guide sent after pairing and on <c>/help</c> or <c>/start</c>.</summary>
    internal const string UsageGuide =
        "Send URLs, photos, or uncompressed image files to save them to Vault. You can also forward messages with links or images.\n" +
        "/search <query> finds saved pages and images.\n" +
        "/similar finds similar images. Use it as a photo caption or reply to an image.\n" +
        "/help shows this guide.";

    private static readonly TimeSpan RecallTimeout = TimeSpan.FromSeconds(20);
    private const string SimilarUsage = "Send a photo with the caption /similar, or reply /similar to an image.";

    /// <inheritdoc />
    public async Task HandleMessageAsync(Message message, TelegramBotTransport transport, CancellationToken cancellationToken)
    {
        if (await actions.TryHandleTagReplyAsync(message, transport, cancellationToken))
        {
            return;
        }
        var text = (message.Text ?? message.Caption).AsSpan().TrimStart();
        if (!text.StartsWith('/'))
        {
            await capture.HandleMessageAsync(message, transport, cancellationToken);
            return;
        }

        var command = ParseCommand(text, out var arguments);
        if (command is "/help" or "/start")
        {
            attempt.Notice = "Could not send the guide. Try /help again.";
            await transport.ReplyAsync(message, UsageGuide, null, cancellationToken);
            return;
        }
        if (command is not ("/search" or "/similar"))
        {
            return;
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(RecallTimeout);
        attempt.Notice = "Could not complete the search.";
        if (command is "/search")
        {
            if (!WorkspaceReadEndpoints.IsValidSearchQuery(arguments))
            {
                await transport.ReplyAsync(message,
                    FormattableString.Invariant($"Use /search followed by a query of up to {WorkspaceReadEndpoints.MaxQueryChars} characters."),
                    null, deadline.Token);
                return;
            }
            var hits = await hybrid.FindAsync(arguments.ToString(), deadline.Token);
            await replies.SendResultsAsync(message, message.From!.Id, hits.Select(hit => new TelegramItemHit(hit.Id, hit.Kind, hit.Tier,
                hit.Title, hit.CanonicalUrl, hit.SourcePageUrl, hit.Preview?.AssetId)), "No matching items.", transport, deadline.Token);
        }
        else if (!arguments.IsEmpty)
        {
            await transport.ReplyAsync(message, SimilarUsage, null, deadline.Token);
        }
        else
        {
            await ReplyWithSimilarImagesAsync(message, transport, deadline.Token);
        }
    }

    /// <inheritdoc />
    public Task HandleCallbackAsync(CallbackQuery callback, TelegramBotTransport transport, CancellationToken cancellationToken) =>
        actions.HandleCallbackAsync(callback, transport, cancellationToken);

    /// <summary>Splits a slash command from its arguments and strips an optional <c>@username</c> target on the command token.</summary>
    private static ReadOnlySpan<char> ParseCommand(ReadOnlySpan<char> text, out ReadOnlySpan<char> arguments)
    {
        var commandEnd = 0;
        while (commandEnd < text.Length && !char.IsWhiteSpace(text[commandEnd]))
        {
            commandEnd++;
        }
        arguments = text[commandEnd..].Trim();
        var command = text[..commandEnd];
        var mentionIndex = command.IndexOf('@');
        return mentionIndex > 1 && mentionIndex + 1 < command.Length &&
            TelegramBotTokenValidator.IsValidBotUsername(command[(mentionIndex + 1)..].ToString())
                ? command[..mentionIndex]
                : command;
    }

    /// <summary>Downloads at most one query image and replies with similar library items without storing the query.</summary>
    private async Task ReplyWithSimilarImagesAsync(Message message, TelegramBotTransport transport, CancellationToken cancellationToken)
    {
        var queryImage = TelegramImageFile.Select(message);
        if (queryImage is null && message.ReplyToMessage is { } reply && TelegramOwnerAllowlist.IsOwnerChat(reply, message.Chat.Id))
        {
            queryImage = TelegramImageFile.Select(reply);
        }
        if (queryImage is null)
        {
            await transport.ReplyAsync(message, SimilarUsage, null, cancellationToken);
            return;
        }
        var bytes = await transport.DownloadAsync(queryImage.FileId, queryImage.DeclaredByteSize, ImageSearch.MaxUploadBytes, cancellationToken);
        var hits = await images.FindUploadedAsync(bytes, bytes.Length, queryImage.MimeType, WorkspaceFilter.All, cancellationToken);
        await replies.SendSimilarResultsAsync(message, message.From!.Id, hits, transport, cancellationToken);
    }
}
