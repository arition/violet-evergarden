using Telegram.Bot;
using Telegram.Bot.Types;

namespace Violet.Api;

/// <summary>Verifies a submitted bot token with Telegram's <c>getMe</c> and <c>getWebhookInfo</c> endpoints without modifying webhook state or consuming updates.</summary>
internal sealed class TelegramBotTokenValidator(TelegramBotConfiguration configuration, IHttpClientFactory clients)
{
    /// <summary>Validates the token format, confirms no webhook is active, and returns the bot's numeric ID and username.</summary>
    internal async Task<(long Id, string? Username)> ValidateAsync(string? token, CancellationToken cancellationToken)
    {
        if (!TelegramBotConfiguration.IsValidTokenFormat(token))
        {
            throw InvalidToken();
        }
        if (!configuration.HasValidApiBaseUrl)
        {
            throw TelegramBotSettingsRejectedException.Conflict("The deployment has an invalid Telegram Bot API origin.");
        }

        BotFullInfo identity;
        WebhookInfo webhook;
        try
        {
            using var http = clients.CreateClient(TelegramBotServices.HttpClientName);
            var bot = new TelegramBotClient(configuration.CreateClientOptions(token), http);
            identity = await bot.GetMe(cancellationToken);
            webhook = await bot.GetWebhookInfo(cancellationToken);
        }
        catch (Exception exception)
        {
            // Telegram SDK exceptions can include the token-bearing request URL or response body.
            cancellationToken.ThrowIfCancellationRequested();
            throw TelegramBotServices.IsRejectedBotToken(exception) ? InvalidToken() : Unavailable();
        }

        if (webhook?.Url is null || identity is not { Id: > 0, IsBot: true } || !IsValidBotUsername(identity.Username))
        {
            throw Unavailable();
        }
        if (webhook.Url.Length != 0)
        {
            throw TelegramBotSettingsRejectedException.Conflict(
                "This bot has an active webhook. Remove it before using this bot with Violet, or choose another bot.");
        }
        return (identity.Id, identity.Username);
    }

    /// <summary>Accepts usernames containing only ASCII letters, digits, and underscores so pairing deep links stay within <c>https://t.me/{username}</c>.</summary>
    internal static bool IsValidBotUsername(string? username) =>
        username is null || username.All(character => char.IsAsciiLetterOrDigit(character) || character == '_');

    /// <summary>Uses the same safe message for malformed and rejected tokens.</summary>
    private static TelegramBotSettingsRejectedException InvalidToken() =>
        TelegramBotSettingsRejectedException.BadRequest("Enter a valid Telegram bot token.");

    /// <summary>Hides transport and response details from the caller.</summary>
    private static TelegramBotSettingsRejectedException Unavailable() =>
        TelegramBotSettingsRejectedException.Unavailable("Violet could not verify the bot with Telegram. Try again later.");
}
