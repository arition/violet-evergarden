using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace Violet.Api;

/// <summary>Receives only updates that passed the private-chat owner check.</summary>
internal interface ITelegramUpdateHandler
{
    /// <summary>Handles a new message or command from the owner.</summary>
    Task HandleMessageAsync(Message message, TelegramBotTransport transport, CancellationToken cancellationToken);

    /// <summary>Handles a button callback that the owner sent from their private chat.</summary>
    Task HandleCallbackAsync(CallbackQuery callback, TelegramBotTransport transport, CancellationToken cancellationToken);
}

/// <summary>Rejects updates before opening a handler scope or running any handler logic.</summary>
internal sealed class TelegramOwnerAllowlist(IServiceScopeFactory scopes)
{
    /// <summary>Dispatches only supported updates sent by the owner in their chat with the bot.</summary>
    public Task DispatchAsync(Update update, long ownerUserId, TelegramBotTransport transport, CancellationToken cancellationToken) => update.Type switch
    {
        UpdateType.Message when update.Message is { SenderChat: null, SenderBusinessBot: null } message &&
            IsOwner(message.From, ownerUserId) && IsOwnerChat(message, ownerUserId) =>
                InvokeAsync((handler, token) => handler.HandleMessageAsync(message, transport, token), cancellationToken),
        UpdateType.CallbackQuery when update.CallbackQuery is { InlineMessageId: null } callback &&
            IsOwner(callback.From, ownerUserId) && IsOwnerChat(callback.Message, ownerUserId) =>
                InvokeAsync((handler, token) => handler.HandleCallbackAsync(callback, transport, token), cancellationToken),
        _ => Task.CompletedTask,
    };

    /// <summary>Uses Telegram's numeric sender ID and rejects bots, usernames, chats, and forwarded authors.</summary>
    private static bool IsOwner(User? sender, long ownerUserId) =>
        ownerUserId > 0 && sender is { IsBot: false } && sender.Id == ownerUserId;

    /// <summary>Rejects group, inline-only, business, and guest contexts, even for the owner.</summary>
    internal static bool IsOwnerChat(Message? message, long ownerUserId) =>
        message is { Chat: { Type: ChatType.Private, IsDirectMessages: false } chat, BusinessConnectionId: null, GuestQueryId: null } &&
        chat.Id == ownerUserId;

    /// <summary>Opens a handler scope only after authorization.</summary>
    private async Task InvokeAsync(Func<ITelegramUpdateHandler, CancellationToken, Task> invoke, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await using var scope = scopes.CreateAsyncScope();
        if (scope.ServiceProvider.GetService<ITelegramUpdateHandler>() is { } handler)
        {
            await invoke(handler, cancellationToken);
        }
    }
}
