using System.Net;

namespace Violet.Api;

/// <summary>Limits ownerless capture and curation to opt-in, direct loopback Development requests.</summary>
internal static class LocalDevelopmentEndpoints
{
    /// <summary>Allows local routes only in Development, with opt-in and no automatic forwarding.</summary>
    internal static bool IsEnabled(WebApplication app) =>
        app.Environment.IsDevelopment() && app.Configuration.GetValue<bool>("Ingestion:EnableDevelopmentEndpoints") &&
        !string.Equals(app.Configuration["ForwardedHeaders_Enabled"], "true", StringComparison.OrdinalIgnoreCase);

    /// <summary>Checks the actual peer and Host before route handlers can bind bodies or open storage.</summary>
    internal static void MapLocalDevelopmentEndpoints(this WebApplication app)
    {
        if (!IsEnabled(app))
        {
            return;
        }

        app.Use(async (context, next) =>
        {
            if (IsLocalDevelopmentRoute(context.Request.Path) && !IsLoopbackRequest(context))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            await next(context);
        });

        app.MapDevelopmentUrlCapture();
        app.MapDevelopmentCuration();
    }

    /// <summary>Checks the unforwarded peer and Host when called before the route's forwarding middleware.</summary>
    internal static bool IsLoopbackRequest(HttpContext context) =>
        context.Connection.RemoteIpAddress is { } peer && IsLoopback(peer) && IsLoopbackHost(context.Request.Host.Host);

    /// <summary>Matches the route prefixes mapped only for local Development capture and curation.</summary>
    private static bool IsLocalDevelopmentRoute(PathString path) =>
        path.StartsWithSegments("/api/ingest/url", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWithSegments("/api/items", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWithSegments("/api/collections", StringComparison.OrdinalIgnoreCase);

    /// <summary>Accepts only a loopback Host value, even when the peer itself is local.</summary>
    private static bool IsLoopbackHost(string host) => string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) ||
        (IPAddress.TryParse(host, out var address) && IsLoopback(address));

    /// <summary>Recognizes IPv4 peers reported by a dual-stack IPv6 socket.</summary>
    private static bool IsLoopback(IPAddress address) => IPAddress.IsLoopback(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address);
}
