using System.Net;

namespace Violet.Api;

/// <summary>Limits ownerless capture and curation to opt-in, direct loopback Development requests.</summary>
internal static class LocalDevelopmentEndpoints
{
    /// <summary>Checks the actual peer and Host before route handlers can bind bodies or open storage.</summary>
    internal static void MapLocalDevelopmentEndpoints(this WebApplication app)
    {
        if (!app.Environment.IsDevelopment() || !app.Configuration.GetValue<bool>("Ingestion:EnableDevelopmentEndpoints") ||
            string.Equals(app.Configuration["ForwardedHeaders_Enabled"], "true", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        app.Use(async (context, next) =>
        {
            if (IsLocalDevelopmentRoute(context.Request.Path) &&
                (context.Connection.RemoteIpAddress is not { } peer || !IsLoopback(peer) || !IsLoopbackHost(context.Request.Host.Host)))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            await next(context);
        });

        app.MapDevelopmentIngestion();
        app.MapDevelopmentCuration();
    }

    /// <summary>Matches the route prefixes mapped by the local Development capture and curation APIs.</summary>
    private static bool IsLocalDevelopmentRoute(PathString path) =>
        path.StartsWithSegments("/api/ingest", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWithSegments("/api/items", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWithSegments("/api/collections", StringComparison.OrdinalIgnoreCase);

    /// <summary>Accepts only a loopback Host value, even when the peer itself is local.</summary>
    private static bool IsLoopbackHost(string host) => string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) ||
        (IPAddress.TryParse(host, out var address) && IsLoopback(address));

    /// <summary>Recognizes IPv4 peers reported by a dual-stack IPv6 socket.</summary>
    private static bool IsLoopback(IPAddress address) => IPAddress.IsLoopback(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address);
}
