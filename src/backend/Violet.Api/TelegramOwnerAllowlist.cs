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
internal sealed class TelegramOwnerAllowlist(IServiceScopeFactory scopes, ILogger<TelegramOwnerAllowlist> logger)
{
    /// <summary>Dispatches only supported updates sent by the owner in their chat with the bot.</summary>
    public Task DispatchAsync(Update update, long ownerUserId, TelegramBotTransport transport, CancellationToken cancellationToken) => update.Type switch
    {
        UpdateType.Message when update.Message is { SenderChat: null, SenderBusinessBot: null } message &&
            IsOwner(message.From, ownerUserId) && IsOwnerChat(message, ownerUserId) =>
                InvokeAsync(message, transport, handler => handler.HandleMessageAsync(message, transport, cancellationToken), cancellationToken),
        UpdateType.CallbackQuery when update.CallbackQuery is { InlineMessageId: null } callback &&
            IsOwner(callback.From, ownerUserId) && IsOwnerChat(callback.Message, ownerUserId) =>
                InvokeAsync(callback.Message!, transport, handler => handler.HandleCallbackAsync(callback, transport, cancellationToken), cancellationToken),
        _ => Task.CompletedTask,
    };

    /// <summary>Uses Telegram's numeric sender ID and rejects bots, usernames, chats, and forwarded authors.</summary>
    private static bool IsOwner(User? sender, long ownerUserId) =>
        ownerUserId > 0 && sender is { IsBot: false } && sender.Id == ownerUserId;

    /// <summary>Rejects group, inline-only, business, and guest contexts, even for the owner.</summary>
    internal static bool IsOwnerChat(Message? message, long ownerUserId) =>
        message is { Chat: { Type: ChatType.Private, IsDirectMessages: false } chat, BusinessConnectionId: null, GuestQueryId: null } &&
        chat.Id == ownerUserId;

    /// <summary>Retries a transient failure once with a fresh context, before advancing the poll offset.</summary>
    private async Task InvokeAsync(Message message, TelegramBotTransport transport, Func<ITelegramUpdateHandler, Task> invoke,
        CancellationToken cancellationToken)
    {
        for (var number = 1; ; number++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (number > 1)
            {
                logger.LogWarning("Telegram capture failed temporarily. Retrying once.");
                await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
            }
            await using var scope = scopes.CreateAsyncScope();
            var attempt = scope.ServiceProvider.GetRequiredService<TelegramUpdateAttempt>();
            try
            {
                await invoke(scope.ServiceProvider.GetRequiredService<ITelegramUpdateHandler>());
                return;
            }
            catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
            {
                // Database and Bot API errors can contain the owner's content or the bot token.
                if (number == 1 && attempt.CanRetry(exception))
                {
                    continue;
                }
                logger.LogWarning("A Telegram update handler failed. Sending the owner a status message.");
                await transport.ReplyAsync(message, attempt.NoticeFor(exception), null, cancellationToken);
                return;
            }
        }
    }
}
