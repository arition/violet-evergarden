using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Telegram.Bot.Types;
using Telegram.Bot.Types.ReplyMarkups;
using Violet.Infrastructure.Curation;
using Violet.Infrastructure.Persistence;
using Violet.Infrastructure.Retention;
using Violet.Infrastructure.Search;

namespace Violet.Api;

/// <summary>Handles scoped inline actions and the owner replies they request.</summary>
internal sealed class TelegramItemActions(TelegramActionState state, VioletDbContext db, CurationService curation,
    ItemDeletion deletion, ImageSearch images, TelegramItemReplies replies)
{
    private const string TagPromptPrefix = "Reply with one tag for: ";
    private const string StaleAction = "This action is no longer available.";
    private const string MissingItem = "The item is no longer available.";
    private static readonly TimeSpan ActionTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Recognizes bot prompts after expiry, use, or restart so their replies cannot fall through to capture.</summary>
    internal async Task<bool> TryHandleTagReplyAsync(Message message, TelegramBotTransport transport, CancellationToken cancellationToken)
    {
        if (message.ReplyToMessage is not { } prompt || prompt.Text?.StartsWith(TagPromptPrefix, StringComparison.Ordinal) != true)
        {
            return false;
        }
        var scope = new TelegramActionScope(message.From!.Id, message.Chat.Id, prompt.Id);
        var reply = await ResolveTagReplyAsync(message.Text, prompt, scope, transport, cancellationToken);
        await transport.ReplyAsync(message, reply, null, cancellationToken);
        return true;
    }

    /// <summary>Resolves callbacks only for the original private bot message and never trusts item IDs from the client.</summary>
    internal async Task HandleCallbackAsync(CallbackQuery callback, TelegramBotTransport transport, CancellationToken cancellationToken)
    {
        if (callback.Message is not { } message || !transport.IsBotMessage(message) || callback.Data is not { } id ||
            state.FindButton(id, new(callback.From.Id, message.Chat.Id, message.Id)) is not { } action)
        {
            await transport.AnswerAsync(callback, StaleAction, cancellationToken);
            return;
        }

        // Answer before looking up the item so the Telegram client's progress indicator clears promptly.
        await transport.AnswerAsync(callback, null, cancellationToken);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(ActionTimeout);
        var token = deadline.Token;
        try
        {
            switch (action.Kind)
            {
                case TelegramButtonKind.FindSimilar:
                    var hits = await images.FindSimilarAsync(action.ItemId, action.AssetId, WorkspaceFilter.All, token);
                    if (hits is null)
                    {
                        await transport.ReplyAsync(message, "The image is no longer available.", null, token);
                        return;
                    }
                    await replies.SendSimilarResultsAsync(message, callback.From.Id, hits, transport, token);
                    break;
                case TelegramButtonKind.ConfirmDelete:
                    var wasRemoved = await deletion.DeleteAsync(action.ItemId, token);
                    state.RemoveButton(id);
                    await transport.ReplyAsync(message, wasRemoved ? "Item deleted." : MissingItem, null, cancellationToken);
                    break;
                default:
                    await SendPromptAsync(message, callback.From.Id, id, action, transport, token);
                    break;
            }
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested && exception is DbException or OperationCanceledException)
        {
            await transport.ReplyAsync(message, "Could not complete the action. Try again.", null, cancellationToken);
        }
    }

    /// <summary>Validates prompt ownership, tag text, and single-tag retry state before writing the manual tag.</summary>
    private async Task<string> ResolveTagReplyAsync(string? text, Message prompt, TelegramActionScope scope, TelegramBotTransport transport,
        CancellationToken cancellationToken)
    {
        if (!transport.IsBotMessage(prompt) || !TelegramOwnerAllowlist.IsOwnerChat(prompt, scope.ChatId) ||
            state.FindTagPrompt(scope) is not { } action)
        {
            return StaleAction;
        }
        if (CurationNames.Normalize(text) is not { } tag)
        {
            return FormattableString.Invariant($"Reply with a tag of up to {CurationNames.MaxChars} characters.");
        }
        if (!action.CanApply(tag))
        {
            return "Reply with the same tag to retry.";
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(ActionTimeout);
        try
        {
            var wasAdded = await curation.AddManualTagAsync(action.ItemId, tag, deadline.Token);
            state.RemoveTagPrompt(scope);
            return wasAdded ? "Tag added." : MissingItem;
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested &&
            exception is DbException or DbUpdateException or OperationCanceledException)
        {
            return "Could not add the tag. Reply with the same tag to retry.";
        }
    }

    /// <summary>Creates a separate send-and-bind step for each mutation so the first tap cannot change the library.</summary>
    private async Task SendPromptAsync(Message message, long senderId, string id, TelegramButton action, TelegramBotTransport transport,
        CancellationToken cancellationToken)
    {
        var item = await db.Items.Where(row => row.Id == action.ItemId).Select(row => new { row.Title, row.CanonicalUrl, row.Kind })
            .SingleOrDefaultAsync(cancellationToken);
        if (item is null)
        {
            state.RemoveButton(id);
            await transport.ReplyAsync(message, MissingItem, null, cancellationToken);
            return;
        }

        var title = TelegramItemReplies.FormatDisplayTitle(item.Title ?? item.CanonicalUrl, TelegramItemReplies.DefaultTitle(item.Kind));
        var isTagPrompt = action.Kind == TelegramButtonKind.AddTag;
        var confirmId = isTagPrompt ? null : TelegramActionState.CreateButtonId();
        var sent = isTagPrompt
            ? await transport.ReplyAsync(message, TagPromptPrefix + title, new ForceReplyMarkup(), cancellationToken)
            : await transport.ReplyAsync(message, $"Permanently delete this item?\n{title}",
                new InlineKeyboardMarkup(InlineKeyboardButton.WithCallbackData("Confirm Delete", confirmId!)), cancellationToken);
        if (sent.Id <= 0 || sent.Chat.Id != message.Chat.Id)
        {
            return;
        }
        var scope = new TelegramActionScope(senderId, message.Chat.Id, sent.Id);
        if (isTagPrompt)
        {
            state.BindTagPrompt(action.ItemId, scope);
        }
        else
        {
            state.BindButton(confirmId!, new(TelegramButtonKind.ConfirmDelete, action.ItemId), scope);
        }
        state.RemoveButton(id);
    }
}
