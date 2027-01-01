using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json.Serialization;
using Telegram.Bot;

namespace Violet.Api;

/// <summary>Identifies who controls the bot credentials on this server.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<TelegramBotManagement>))]
internal enum TelegramBotManagement
{
    /// <summary>The operator supplies the credentials. Settings is read-only.</summary>
    Deployment,

    /// <summary>The owner manages the bot from Settings.</summary>
    Owner,

    /// <summary>Deployment credentials and an owner key directory are both set, so the bot stays off.</summary>
    Unavailable,
}

/// <summary>Resolves Telegram bot management mode, deployment credentials, and the Bot API base URL from configuration.</summary>
internal sealed class TelegramBotConfiguration
{
    private const long MaxUserId = (1L << 52) - 1;
    private const int MaxBotIdDigits = 16;

    /// <summary>Reads <c>TelegramBot</c> settings. Any deployment credential disables fallback to a stored owner token.</summary>
    public TelegramBotConfiguration(IConfiguration configuration)
    {
        var token = configuration["TelegramBot:Token"];
        var ownerUserId = configuration["TelegramBot:OwnerUserId"];
        HasDeploymentToken = !string.IsNullOrEmpty(token);
        var hasDeploymentCredentials = HasDeploymentToken || !string.IsNullOrEmpty(ownerUserId);

        if (!hasDeploymentCredentials)
        {
            Management = TelegramBotManagement.Owner;
        }
        else if (configuration["TelegramBot:OwnerSettings:KeyDirectory"] is null)
        {
            Management = TelegramBotManagement.Deployment;
        }
        else
        {
            Management = TelegramBotManagement.Unavailable;
        }

        var apiBaseUrl = configuration["TelegramBot:ApiBaseUrl"];
        HasValidApiBaseUrl = apiBaseUrl is null || IsValidApiBaseUrl(apiBaseUrl);
        ApiBaseUrl = HasValidApiBaseUrl ? apiBaseUrl?.TrimEnd('/') : null;

        if (Management == TelegramBotManagement.Deployment && HasValidApiBaseUrl && IsValidTokenFormat(token) &&
            long.TryParse(ownerUserId, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedOwnerId) &&
            IsValidUserId(parsedOwnerId))
        {
            DeploymentToken = token;
            DeploymentOwnerUserId = parsedOwnerId;
        }
    }

    /// <summary>Active credential source for this process.</summary>
    internal TelegramBotManagement Management { get; }

    /// <summary>Whether <c>TelegramBot:Token</c> is non-empty, even when deployment settings are incomplete.</summary>
    internal bool HasDeploymentToken { get; }

    /// <summary>Validated deployment bot token when <see cref="Management" /> is <see cref="TelegramBotManagement.Deployment" /> and all deployment settings are valid.</summary>
    internal string? DeploymentToken { get; }

    /// <summary>Validated numeric Telegram user ID paired through deployment configuration.</summary>
    internal long? DeploymentOwnerUserId { get; }

    /// <summary>Validated custom Bot API origin without a trailing slash, or <see langword="null" /> for Telegram's public Bot API.</summary>
    internal string? ApiBaseUrl { get; }

    /// <summary>Whether <c>TelegramBot:ApiBaseUrl</c> is unset or a valid HTTP(S) origin without path, query, fragment, or user info.</summary>
    internal bool HasValidApiBaseUrl { get; }

    /// <summary>Creates SDK client options with automatic retries disabled and the configured Bot API origin.</summary>
    internal TelegramBotClientOptions CreateClientOptions(string token) => new(token, ApiBaseUrl) { RetryThreshold = 0 };

    /// <summary>Checks that a Telegram user ID is positive and fits in 52 bits.</summary>
    internal static bool IsValidUserId(long userId) => userId is > 0 and <= MaxUserId;

    /// <summary>Checks the <c>{botId}:{secret}</c> token format before using the value in a Bot API URL.</summary>
    internal static bool IsValidTokenFormat([NotNullWhen(true)] string? token)
    {
        if (string.IsNullOrEmpty(token) || token.Contains('\0'))
        {
            return false;
        }
        var separator = token.IndexOf(':');
        if (separator is < 1 or > MaxBotIdDigits || separator == token.Length - 1 ||
            !long.TryParse(token.AsSpan(0, separator), NumberStyles.None, CultureInfo.InvariantCulture, out var botId) || botId <= 0)
        {
            return false;
        }
        foreach (var character in token.AsSpan(separator + 1))
        {
            if (!char.IsAsciiLetterOrDigit(character) && character is not ('-' or '_'))
            {
                return false;
            }
        }
        return true;
    }

    /// <summary>Accepts only an HTTP(S) origin because the SDK appends <c>/bot{token}</c> directly to it. Paths that normalize to <c>/</c> are also rejected.</summary>
    private static bool IsValidApiBaseUrl(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.IsWellFormedOriginalString() &&
        uri.Scheme is "http" or "https" && uri.Host.Length != 0 && uri.UserInfo.Length == 0 &&
        uri.AbsolutePath == "/" && uri.Query.Length == 0 && uri.Fragment.Length == 0 &&
        value.AsSpan(uri.Scheme.Length).StartsWith("://", StringComparison.Ordinal) &&
        value.AsSpan(uri.Scheme.Length + "://".Length).TrimEnd('/').IndexOfAny('/', '@') < 0;
}
