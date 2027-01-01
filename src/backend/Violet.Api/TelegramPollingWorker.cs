using Telegram.Bot;
using Telegram.Bot.Exceptions;
using Telegram.Bot.Types;
using Telegram.Bot.Types.Enums;

namespace Violet.Api;

/// <summary>Long-polls the Bot API and acknowledges batches after the allowlist has handled them.</summary>
internal sealed class TelegramPollingWorker(TelegramBotConfiguration configuration, IHttpClientFactory clients,
    TelegramOwnerAllowlist allowlist, ILogger<TelegramPollingWorker> logger) : BackgroundService
{
    private const int PollTimeoutSeconds = 25;
    private const int BatchSize = 20;
    private const int MaxRetrySeconds = 30;
    private const int MaxRateLimitSeconds = 60;
    private static readonly UpdateType[] AllowedUpdates = [UpdateType.Message, UpdateType.CallbackQuery];

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (configuration.Management == TelegramBotManagement.Owner)
        {
            return;
        }
        if (!configuration.HasValidApiBaseUrl)
        {
            logger.LogWarning("Telegram polling is off. Set TelegramBot:ApiBaseUrl to an HTTP(S) origin without a path, or remove it.");
            return;
        }
        if (configuration.DeploymentToken is not { } token || configuration.DeploymentOwnerUserId is not { } ownerUserId)
        {
            logger.LogWarning("Telegram polling is off. Set a valid bot token and numeric owner user ID without an owner key directory.");
            return;
        }

        using var http = clients.CreateClient(TelegramBotServices.HttpClientName);
        var options = configuration.CreateClientOptions(token);
        var bot = new TelegramBotClient(options, http);
        var transport = new TelegramBotTransport(http, bot, options);
        try
        {
            await PollAsync(bot, transport, ownerUserId, stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>Processes one batch at a time and backs off after a failed poll.</summary>
    private async Task PollAsync(TelegramBotClient bot, TelegramBotTransport transport, long ownerUserId,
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
            catch (Exception exception)
            {
                stoppingToken.ThrowIfCancellationRequested();
                // SDK errors can include the token-bearing URL or an API response. Log only fixed text.
                if (TelegramBotServices.IsRejectedBotToken(exception))
                {
                    logger.LogWarning("Telegram rejected the bot credentials. Polling stopped until restart.");
                    return;
                }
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
                        await allowlist.DispatchAsync(update, ownerUserId, transport, stoppingToken);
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
