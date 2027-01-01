using Telegram.Bot;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace Violet.Api;

/// <summary>Long-polls the Telegram Bot API, reloads owner-managed bot settings, and reports live status.</summary>
internal sealed class TelegramPollingWorker(TelegramBotConfiguration configuration, IHttpClientFactory clients,
    TelegramOwnerAllowlist allowlist, IServiceScopeFactory scopes, TelegramBotRuntime runtime, ILogger<TelegramPollingWorker> logger) : BackgroundService
{
    private const string PairingConfirmation = """
        Paired with Violet.

        Send links, photos, uncompressed image files, or forwarded messages to save them to your Vault.
        /search <query> finds saved pages and images.
        /similar finds similar images. Use it as a photo caption or reply to an image.
        /help shows this guide.
        """;
    private const int PollTimeoutSeconds = 25;
    private const int BatchSize = 20;
    private const int MaxRetrySeconds = 30;
    private const int MaxRateLimitSeconds = 60;
    private static readonly TimeSpan RevisionCheckInterval = TimeSpan.FromSeconds(2);
    private static readonly BotCommand[] Commands =
    [
        new("search", "Search saved pages and images"),
        new("similar", "Find similar images"),
        new("help", "Show the capture and search guide"),
    ];
    private static readonly UpdateType[] AllowedUpdates = [UpdateType.Message, UpdateType.CallbackQuery];
    private readonly SemaphoreSlim revisionGate = new(1, 1);
    private long activeRevision;
    private long? rejectedRevision;

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!configuration.HasValidApiBaseUrl)
        {
            runtime.Report(0, TelegramBotStatus.Blocked);
            logger.LogWarning("Telegram polling is off. Set TelegramBot:ApiBaseUrl to an HTTP(S) origin without a path, or remove it.");
            return;
        }
        try
        {
            if (configuration.Management == TelegramBotManagement.Owner)
            {
                await WatchOwnerSettingsAsync(stoppingToken);
            }
            else if (configuration.DeploymentToken is { } token && configuration.DeploymentOwnerUserId is { } ownerUserId)
            {
                await RunSessionAsync(token, ownerUserId, botUsername: null, stoppingToken);
            }
            else
            {
                runtime.Report(0, TelegramBotStatus.Blocked);
                logger.LogWarning("Telegram polling is off. Set a valid bot token and numeric owner user ID without an owner key directory.");
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>Watches owner-managed settings revisions and retries after transient database failures without stopping the host.</summary>
    private async Task WatchOwnerSettingsAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            using var session = runtime.CreateSession(stoppingToken);
            try
            {
                var snapshot = await ReadOwnerSettingsAsync(session.Token);
                session.Token.ThrowIfCancellationRequested();
                await RunOwnerRevisionAsync(snapshot, session);
            }
            catch (OperationCanceledException) when (session.IsCancellationRequested)
            {
                // A local settings commit canceled the active poll or idle wait so the next iteration can reload immediately.
            }
            catch (Exception) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning("Could not load Telegram polling settings. Retrying shortly.");
                await Task.Delay(RevisionCheckInterval, stoppingToken);
            }
        }
    }

    /// <summary>Runs one owner-managed settings revision while polling for external database or key-file changes.</summary>
    private async Task RunOwnerRevisionAsync(TelegramBotSettingsSnapshot snapshot, CancellationTokenSource session)
    {
        // Restoring key files or receiving a late notification must not retry a token revision that Telegram already rejected.
        var status = snapshot.Token is not null && rejectedRevision == snapshot.Revision
            ? TelegramBotStatus.AuthError : snapshot.View.Status;
        if (status == TelegramBotStatus.Blocked && runtime.Status != TelegramBotStatus.Blocked)
        {
            logger.LogWarning("Telegram polling is blocked. The stored bot token could not be decrypted. Check the Telegram key directory.");
        }
        activeRevision = snapshot.Revision;
        runtime.Report(activeRevision, status);
        var polling = status != TelegramBotStatus.AuthError && snapshot.Token is { } token
            ? RunSessionAsync(token, snapshot.OwnerUserId, snapshot.View.BotUsername, session.Token)
            : Task.CompletedTask;
        try
        {
            while (!polling.IsFaulted)
            {
                await Task.Delay(RevisionCheckInterval, session.Token);
                if (await NeedsOwnerReloadAsync(snapshot, session.Token))
                {
                    return;
                }
            }
        }
        finally
        {
            await session.CancelAsync();
            await polling;
        }
    }

    /// <summary>Reads the current owner settings snapshot in a short-lived DI scope.</summary>
    private async Task<TelegramBotSettingsSnapshot> ReadOwnerSettingsAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<TelegramBotSettingsStore>().ReadAsync(cancellationToken);
    }

    /// <summary>Checks in a short-lived DI scope whether external commits or key-file changes invalidated the active snapshot.</summary>
    private async Task<bool> NeedsOwnerReloadAsync(TelegramBotSettingsSnapshot snapshot, CancellationToken cancellationToken)
    {
        // Wait for any in-flight pairing commit to update activeRevision before comparing against the database.
        await revisionGate.WaitAsync(cancellationToken);
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            return await scope.ServiceProvider.GetRequiredService<TelegramBotSettingsStore>()
                .NeedsReloadAsync(snapshot, activeRevision, cancellationToken);
        }
        finally
        {
            revisionGate.Release();
        }
    }

    /// <summary>Resolves deployment identity, registers the command menu, and polls until canceled or rejected.</summary>
    private async Task RunSessionAsync(string token, long? ownerUserId, string? botUsername, CancellationToken cancellationToken)
    {
        using var http = clients.CreateClient(TelegramBotServices.HttpClientName);
        var options = configuration.CreateClientOptions(token);
        var bot = new TelegramBotClient(options, http);
        var transport = new TelegramBotTransport(http, bot, options);
        if (configuration.Management == TelegramBotManagement.Deployment)
        {
            botUsername = await TryResolveBotUsernameAsync(bot, cancellationToken);
            runtime.Report(activeRevision, TelegramBotStatus.Running, botUsername);
        }
        await TryRegisterCommandsAsync(bot, cancellationToken);
        try
        {
            await PollAsync(bot, transport, ownerUserId, botUsername, cancellationToken);
        }
        catch (Exception exception) when (TelegramBotServices.IsRejectedBotToken(exception))
        {
            cancellationToken.ThrowIfCancellationRequested();
            rejectedRevision = activeRevision;
            runtime.Report(activeRevision, TelegramBotStatus.AuthError, botUsername);
            logger.LogWarning("Telegram rejected the bot credentials. Polling stopped until credentials change.");
        }
    }

    /// <summary>Looks up the bot username for Settings display in deployment mode without blocking polling on failure.</summary>
    private async Task<string?> TryResolveBotUsernameAsync(TelegramBotClient bot, CancellationToken cancellationToken)
    {
        try
        {
            var identity = await bot.GetMe(cancellationToken);
            return identity.IsBot && TelegramBotTokenValidator.IsValidBotUsername(identity.Username) ? identity.Username : null;
        }
        catch (Exception)
        {
            cancellationToken.ThrowIfCancellationRequested();
            logger.LogWarning("Could not resolve the Telegram bot username. Polling will continue.");
            return null;
        }
    }

    /// <summary>Registers the bot's slash-command menu on session startup without blocking polling on failure.</summary>
    private async Task TryRegisterCommandsAsync(TelegramBotClient bot, CancellationToken cancellationToken)
    {
        try
        {
            await bot.SetMyCommands(Commands, cancellationToken: cancellationToken);
        }
        catch (Exception)
        {
            cancellationToken.ThrowIfCancellationRequested();
            logger.LogWarning("Could not register the Telegram command menu. Polling will continue.");
        }
    }

    /// <summary>Pairs the sender when they submit a valid <c>/start &lt;code&gt;</c> challenge from their own private chat.</summary>
    private async Task<long?> TryPairAsync(Message message, string? botUsername, CancellationToken cancellationToken)
    {
        if (message is not { SenderChat: null, SenderBusinessBot: null, From: { IsBot: false } sender, Text: { } text } ||
            !TelegramBotConfiguration.IsValidUserId(sender.Id) || !TelegramOwnerAllowlist.IsOwnerChat(message, sender.Id) ||
            !TryParseStartCode(text, botUsername, out var codeRange))
        {
            return null;
        }

        var displayName = FormatOwnerDisplayName(sender);
        await revisionGate.WaitAsync(cancellationToken);
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var store = scope.ServiceProvider.GetRequiredService<TelegramBotSettingsStore>();
            if (!await store.TryConsumePairingAsync(text.AsSpan(codeRange), sender.Id, displayName, activeRevision, cancellationToken))
            {
                return null;
            }
            activeRevision++;
            runtime.Report(activeRevision, TelegramBotStatus.Running);
            return sender.Id;
        }
        finally
        {
            revisionGate.Release();
        }
    }

    /// <summary>Extracts the single argument of <c>/start</c> or <c>/start@bot</c> addressed to this bot.</summary>
    private static bool TryParseStartCode(string text, string? botUsername, out Range codeRange)
    {
        codeRange = default;
        var separator = text.IndexOf(' ');
        if (separator < 0)
        {
            return false;
        }
        const string addressedStart = "/start@";
        var command = text.AsSpan(0, separator);
        var isAddressedToBot = !string.IsNullOrEmpty(botUsername) &&
            command.StartsWith(addressedStart, StringComparison.Ordinal) &&
            command[addressedStart.Length..].Equals(botUsername, StringComparison.OrdinalIgnoreCase);
        if (command is not "/start" && !isAddressedToBot)
        {
            return false;
        }
        codeRange = (separator + 1)..;
        var code = text.AsSpan(codeRange);
        return !code.IsEmpty && !code.Contains(' ');
    }

    /// <summary>Formats a single-line owner label from the Telegram profile, preferring <c>@username</c>.</summary>
    private static string FormatOwnerDisplayName(User sender)
    {
        var rawLabel = !string.IsNullOrWhiteSpace(sender.Username)
            ? $"@{sender.Username.Trim()}"
            : $"{sender.FirstName} {sender.LastName}";
        return TelegramItemReplies.FormatDisplayTitle(rawLabel, FormattableString.Invariant($"Telegram user {sender.Id}"));
    }

    /// <summary>Processes one batch at a time and backs off after a failed poll.</summary>
    private async Task PollAsync(TelegramBotClient bot, TelegramBotTransport transport, long? ownerUserId, string? botUsername,
        CancellationToken stoppingToken)
    {
        int? offset = null;
        var retrySeconds = 1;
        while (!stoppingToken.IsCancellationRequested)
        {
            Update[] updates;
            try
            {
                updates = await bot.GetUpdates(offset, BatchSize, PollTimeoutSeconds, AllowedUpdates, stoppingToken);
            }
            catch (Exception exception) when (!TelegramBotServices.IsRejectedBotToken(exception))
            {
                stoppingToken.ThrowIfCancellationRequested();
                // SDK errors can include the token-bearing URL or an API response. Log only fixed text.
                var rateLimitSeconds = (exception as ApiRequestException)?.Parameters?.RetryAfter ?? 0;
                var delaySeconds = Math.Clamp(rateLimitSeconds, retrySeconds, MaxRateLimitSeconds);
                logger.LogWarning("Telegram polling failed. Retrying in {DelaySeconds} seconds.", delaySeconds);
                await Task.Delay(TimeSpan.FromSeconds(delaySeconds), stoppingToken);
                retrySeconds = Math.Min(retrySeconds * 2, MaxRetrySeconds);
                continue;
            }

            retrySeconds = 1;
            // An empty response has acknowledged the previous batch. Clear the offset so a fresh sequence
            // after a week of inactivity cannot be mistaken for already-confirmed updates.
            if (updates.Length == 0)
            {
                offset = null;
                await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
                continue;
            }

            var nextOffset = offset;
            foreach (var update in updates)
            {
                stoppingToken.ThrowIfCancellationRequested();
                if (update is not { Id: > 0 and < int.MaxValue })
                {
                    continue;
                }
                if (offset is null || update.Id >= offset)
                {
                    try
                    {
                        if (ownerUserId is { } pairedOwnerUserId)
                        {
                            await allowlist.DispatchAsync(update, pairedOwnerUserId, transport, stoppingToken);
                        }
                        else if (configuration.Management == TelegramBotManagement.Owner &&
                            update is { Type: UpdateType.Message, Message: { } message })
                        {
                            // Keep the paired owner active for later updates in this batch even if sending the confirmation fails.
                            ownerUserId = await TryPairAsync(message, botUsername, stoppingToken);
                            if (ownerUserId is not null)
                            {
                                await transport.ReplyAsync(message, PairingConfirmation, null, stoppingToken);
                            }
                        }
                    }
                    catch (Exception)
                    {
                        stoppingToken.ThrowIfCancellationRequested();
                        logger.LogWarning("A Telegram update handler failed. The worker will continue with later updates.");
                    }
                }
                // Advance past unauthorized and out-of-sequence IDs so they cannot stall later owner updates.
                nextOffset = Math.Max(nextOffset ?? 0, update.Id + 1);
            }
            if (nextOffset == offset)
            {
                offset = null;
                await Task.Delay(TimeSpan.FromSeconds(1), stoppingToken);
            }
            else
            {
                offset = nextOffset;
            }
        }
    }
}
