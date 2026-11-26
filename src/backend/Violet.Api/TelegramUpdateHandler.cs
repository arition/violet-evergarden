using System.Data.Common;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Types;
using Violet.Infrastructure.Search;

namespace Violet.Api;

/// <summary>Routes authorized messages to recall, tag replies, or ordinary Vault capture.</summary>
internal sealed class TelegramUpdateHandler(TelegramCaptureHandler capture, TelegramItemReplies replies, TelegramItemActions actions,
    HybridSearch hybrid, ImageSearch images) : ITelegramUpdateHandler
{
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
        if (!text.StartsWith("/", StringComparison.Ordinal))
        {
            await capture.HandleMessageAsync(message, transport, cancellationToken);
            return;
        }
        var commandEnd = 0;
        while (commandEnd < text.Length && !char.IsWhiteSpace(text[commandEnd]))
        {
            commandEnd++;
        }
        var command = text[..commandEnd];
        var arguments = text[commandEnd..].Trim();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(RecallTimeout);
        try
        {
            if (command.SequenceEqual("/search"))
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
            else if (command.SequenceEqual("/similar"))
            {
                await FindUploadedAsync(message, arguments.IsEmpty, transport, deadline.Token);
            }
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested && exception is
            (ApiRequestException or RequestException or HttpRequestException or InvalidDataException or IOException or DbException or OperationCanceledException))
        {
            await transport.ReplyAsync(message, "Could not complete the search.", null, cancellationToken);
        }
    }

    /// <inheritdoc />
    public Task HandleCallbackAsync(CallbackQuery callback, TelegramBotTransport transport, CancellationToken cancellationToken) =>
        actions.HandleCallbackAsync(callback, transport, cancellationToken);

    /// <summary>Downloads at most one query image and never passes it to capture or blob storage.</summary>
    private async Task FindUploadedAsync(Message message, bool hasNoArguments, TelegramBotTransport transport,
        CancellationToken cancellationToken)
    {
        var queryImage = TelegramImageFile.Select(message);
        if (queryImage is null && message.ReplyToMessage is { } reply && TelegramOwnerAllowlist.IsOwnerChat(reply, message.Chat.Id))
        {
            queryImage = TelegramImageFile.Select(reply);
        }
        if (!hasNoArguments || queryImage is null)
        {
            await transport.ReplyAsync(message, SimilarUsage, null, cancellationToken);
            return;
        }
        var bytes = await transport.DownloadAsync(queryImage.FileId, queryImage.DeclaredByteSize, ImageSearch.MaxUploadBytes, cancellationToken);
        var hits = await images.FindUploadedAsync(bytes, bytes.Length, queryImage.MimeType, WorkspaceFilter.All, cancellationToken);
        await replies.SendSimilarResultsAsync(message, message.From!.Id, hits, transport, cancellationToken);
    }
}
