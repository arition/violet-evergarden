using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Telegram.Bot;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;
using Violet.Api;
using Xunit;

namespace Violet.Tests;

/// <summary>Checks the owner boundary before any Telegram command, capture, or callback handler can run.</summary>
public sealed class TelegramOwnerAllowlistTests
{
    private const long OwnerId = 4_294_967_301;

    /// <summary>Rejects unsupported updates and senders without activating a handler.</summary>
    [Fact]
    public async Task UnauthorizedOrUnsupportedUpdatesDoNotReachHandlers()
    {
        var activations = 0;
        var handler = new RecordingHandler();
        await using var services = new ServiceCollection()
            .AddScoped<ITelegramUpdateHandler>(_ => { activations++; return handler; })
            .BuildServiceProvider();
        var allowlist = new TelegramOwnerAllowlist(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<TelegramOwnerAllowlist>.Instance);
        var owner = new User { Id = OwnerId };
        var stranger = new User { Id = OwnerId + 1, Username = "owner" };
        var bot = new User { Id = OwnerId, IsBot = true };
        var privateChat = new Chat { Id = OwnerId, Type = ChatType.Private };
        var otherPrivateChat = new Chat { Id = stranger.Id, Type = ChatType.Private };
        var group = new Chat { Id = OwnerId, Type = ChatType.Supergroup };
        var updates = new Update[]
        {
            new() { Message = new Message { From = stranger, Chat = privateChat, Text = "/search private" } },
            new() { Message = new Message { From = stranger, Chat = otherPrivateChat, Text = "https://example.org/article" } },
            new() { Message = new Message { Chat = privateChat, Text = "/similar" } },
            new() { Message = new Message { From = bot, Chat = privateChat } },
            new() { Message = new Message { From = owner, Chat = group } },
            new() { Message = new Message { From = owner, Chat = otherPrivateChat } },
            new() { Message = new Message { From = owner, Chat = new Chat { Id = OwnerId } } },
            new() { Message = new Message { From = owner, Chat = new Chat { Id = OwnerId, Type = ChatType.Private, IsDirectMessages = true } } },
            new() { Message = new Message { From = owner } },
            new() { Message = new Message { From = owner, Chat = privateChat, SenderChat = group } },
            new() { Message = new Message { From = owner, Chat = privateChat, SenderBusinessBot = bot } },
            new() { Message = new Message { From = owner, Chat = privateChat, BusinessConnectionId = "business" } },
            new() { Message = new Message { From = owner, Chat = privateChat, GuestQueryId = "guest" } },
            new() { CallbackQuery = new CallbackQuery { From = stranger, Message = new Message { From = owner, Chat = privateChat }, Data = "delete" } },
            new() { CallbackQuery = new CallbackQuery { Message = new Message { Chat = privateChat }, Data = "delete" } },
            new() { CallbackQuery = new CallbackQuery { From = owner, Message = new Message { Chat = group }, Data = "delete" } },
            new() { CallbackQuery = new CallbackQuery { From = owner, InlineMessageId = "inline", Data = "delete" } },
            new() { EditedMessage = new Message { From = owner, Chat = privateChat } },
            new() { ChannelPost = new Message { From = owner, Chat = group } },
            new() { InlineQuery = new InlineQuery { From = owner } },
            new(),
        };

        using var http = CreateUnusedHttpClient();
        var transport = CreateTransport(http);
        foreach (var update in updates)
        {
            await allowlist.DispatchAsync(update, OwnerId, transport, TestContext.Current.CancellationToken);
        }

        Assert.Equal(0, activations);
        Assert.Empty(handler.Received);
    }

    /// <summary>Accepts the actual private sender, even if someone else wrote the forwarded or callback message.</summary>
    [Fact]
    public async Task PrivateOwnerMessageAndCallbackReachTheirHandlers()
    {
        var handler = new RecordingHandler();
        await using var services = new ServiceCollection().AddScoped<TelegramUpdateAttempt>()
            .AddScoped<ITelegramUpdateHandler>(_ => handler).BuildServiceProvider();
        var allowlist = new TelegramOwnerAllowlist(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<TelegramOwnerAllowlist>.Instance);
        var owner = new User { Id = OwnerId };
        var chat = new Chat { Id = OwnerId, Type = ChatType.Private };
        var message = new Message
        {
            From = owner,
            Chat = chat,
            ForwardOrigin = new MessageOriginUser { SenderUser = new User { Id = OwnerId + 1 } },
        };
        var callback = new CallbackQuery
        {
            From = owner,
            Message = new Message { From = new User { Id = 77, IsBot = true }, Chat = chat },
            Data = "find-similar",
        };

        using var http = CreateUnusedHttpClient();
        var transport = CreateTransport(http);
        await allowlist.DispatchAsync(new Update { Message = message }, OwnerId, transport, TestContext.Current.CancellationToken);
        await allowlist.DispatchAsync(new Update { CallbackQuery = callback }, OwnerId, transport, TestContext.Current.CancellationToken);

        Assert.Collection(handler.Received, received => Assert.Same(message, received), received => Assert.Same(callback, received));
    }

    /// <summary>Fails if the recording handler ever tries to reach the network.</summary>
    private static HttpClient CreateUnusedHttpClient() => new(new UrlCaptureFixture(_ => throw new InvalidOperationException("Unexpected request.")));

    /// <summary>Supplies a synthetic connection for private-chat dispatch.</summary>
    private static TelegramBotTransport CreateTransport(HttpClient http)
    {
        var options = new TelegramBotClientOptions("123456789:synthetic-telegram-token");
        return new TelegramBotTransport(http, new TelegramBotClient(options, http), options);
    }

    /// <summary>Records every invocation of the downstream handler seam.</summary>
    private sealed class RecordingHandler : ITelegramUpdateHandler
    {
        public List<object> Received { get; } = [];

        /// <inheritdoc />
        public Task HandleMessageAsync(Message message, TelegramBotTransport transport, CancellationToken cancellationToken)
        {
            Received.Add(message);
            return Task.CompletedTask;
        }

        /// <inheritdoc />
        public Task HandleCallbackAsync(CallbackQuery callback, TelegramBotTransport transport, CancellationToken cancellationToken)
        {
            Received.Add(callback);
            return Task.CompletedTask;
        }
    }
}
