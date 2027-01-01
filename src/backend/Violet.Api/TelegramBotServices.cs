using System.Net;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using Telegram.Bot.Exceptions;

namespace Violet.Api;

/// <summary>Registers Telegram bot configuration, encrypted settings storage, and outbound polling services.</summary>
internal static class TelegramBotServices
{
    internal const string HttpClientName = "TelegramBot";

    /// <summary>Keeps token-bearing Bot API URLs out of HTTP logging and distributed request tracing.</summary>
    public static void AddTelegramBot(this IServiceCollection services)
    {
        services.AddHttpClient(HttpClientName, client =>
        {
            client.Timeout = TimeSpan.FromSeconds(35);
            client.MaxResponseContentBufferSize = 8 * 1024 * 1024;
        })
        .RemoveAllLoggers()
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
        {
            ActivityHeadersPropagator = null,
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            MaxResponseHeadersLength = 32,
            MaxResponseDrainSize = 0,
            ConnectTimeout = TimeSpan.FromSeconds(5),
            PooledConnectionLifetime = TimeSpan.FromMinutes(3),
            SslOptions = new SslClientAuthenticationOptions
            {
                CertificateChainPolicy = new X509ChainPolicy { DisableCertificateDownloads = true },
            },
        });
        services.AddSingleton<ITelegramBotKeyRing, TelegramBotKeyRing>();
        services.AddSingleton<TelegramBotConfiguration>();
        services.AddSingleton<TelegramBotRuntime>();
        services.AddSingleton<TelegramBotTokenValidator>();
        services.AddScoped<TelegramBotSettingsStore>();
        services.AddScoped<TelegramUpdateAttempt>();
        services.AddSingleton<TelegramOwnerAllowlist>();
        services.AddSingleton<TelegramActionState>();
        services.AddScoped<TelegramItemReplies>();
        services.AddScoped<TelegramCaptureHandler>();
        services.AddScoped<TelegramItemActions>();
        services.AddScoped<ITelegramUpdateHandler, TelegramUpdateHandler>();
        services.AddHostedService<TelegramPollingWorker>();
    }

    /// <summary>Returns true when Telegram rejects the bot token with HTTP 401 or 404.</summary>
    internal static bool IsRejectedBotToken(Exception exception) =>
        exception is ApiRequestException { ErrorCode: 401 or 404 } or
            RequestException { HttpStatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.NotFound };
}
