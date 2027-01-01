using System.Net.Security;
using System.Security.Cryptography.X509Certificates;

namespace Violet.Api;

/// <summary>Registers Telegram bot key storage and the outbound polling pipeline.</summary>
internal static class TelegramBotServices
{
    internal const string HttpClientName = "TelegramBot";

    /// <summary>Keeps the token-bearing Bot API URL out of HTTP logging and request tracing.</summary>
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
        services.AddScoped<TelegramUpdateAttempt>();
        services.AddSingleton<TelegramOwnerAllowlist>();
        services.AddSingleton<TelegramActionState>();
        services.AddScoped<TelegramItemReplies>();
        services.AddScoped<TelegramCaptureHandler>();
        services.AddScoped<TelegramItemActions>();
        services.AddScoped<ITelegramUpdateHandler, TelegramUpdateHandler>();
        services.AddHostedService<TelegramPollingWorker>();
    }
}
