using Npgsql;

namespace Violet.Api;

/// <summary>Authenticates device Bearers before a scoped capture endpoint can read its body.</summary>
internal static class DeviceCaptureAuthentication
{
    private static readonly TimeSpan RequestDeadline = TimeSpan.FromSeconds(15);

    /// <summary>Accepts only live capture tokens at the configured HTTPS origin, with no session fallback.</summary>
    internal static async Task InvokeAsync(HttpContext context, RequestDelegate next)
    {
        var access = context.RequestServices.GetRequiredService<OwnerAuthAccess>();
        context.Response.Headers.CacheControl = "no-store";
        if (access.Origin is null)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        if (!access.IsTransportAllowed(context.Request))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        if (ReadBearerDigest(context.Request) is not { } digest)
        {
            Reject(context);
            return;
        }
        if (string.IsNullOrWhiteSpace(context.RequestServices.GetRequiredService<IConfiguration>().GetConnectionString("Violet")))
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }

        var tokens = context.RequestServices.GetRequiredService<DeviceTokenStore>();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        deadline.CancelAfter(RequestDeadline);
        try
        {
            if (!await tokens.CanCaptureAsync(digest, deadline.Token))
            {
                Reject(context);
                return;
            }
        }
        catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }
        catch (Exception exception) when (exception is NpgsqlException or InvalidOperationException { InnerException: NpgsqlException })
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }
        await next(context);
    }

    /// <summary>Rejects missing, duplicate or malformed Authorization header values before database access.</summary>
    private static byte[]? ReadBearerDigest(HttpRequest request)
    {
        const string prefix = "Bearer ";
        var values = request.Headers.Authorization;
        if (values is not [string header] || !header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        var token = header.AsSpan(prefix.Length).Trim(" \t");
        return AuthTokens.Hash(token, AuthTokens.DevicePrefix);
    }

    /// <summary>Returns the same challenge for absent, unknown, out-of-scope and revoked credentials.</summary>
    private static void Reject(HttpContext context)
    {
        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        context.Response.Headers.WWWAuthenticate = "Bearer";
    }
}
