using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Mvc;
using Violet.Infrastructure.Ingestion;
using Violet.Infrastructure.UrlCapture;

namespace Violet.Api;

/// <summary>Maps scoped device capture separately from local-only server-side URL capture.</summary>
internal static class IngestionEndpoints
{
    private const int MaxUrlBodyBytes = 32 * 1024;
    private const int MaxPreflightBodyBytes = 128 * 1024;
    private const int MaxCaptureBodyBytes = 64 * 1024 * 1024;

    /// <summary>Applies the Bearer check before binding capture bodies, except on the opt-in direct Development listener.</summary>
    internal static void MapDeviceCapture(this WebApplication app)
    {
        var access = app.Services.GetRequiredService<OwnerAuthAccess>();
        var isLocalDevelopmentEnabled = LocalDevelopmentEndpoints.IsEnabled(app);
        if (access.Origin is null && !isLocalDevelopmentEnabled)
        {
            return;
        }
        app.UseWhen(context => IsDeviceCaptureRoute(context) && !CanUseLocalCapture(context, isLocalDevelopmentEnabled), branch =>
        {
            if (access.Forwarding is { } forwarding)
            {
                branch.UseWhen(context => context.Connection.RemoteIpAddress is not null,
                    proxy => proxy.UseForwardedHeaders(forwarding));
            }
            branch.Use(DeviceCaptureAuthentication.InvokeAsync);
        });

        var routes = app.MapGroup("/api/ingest").WithMetadata(new DeviceCaptureRoute());
        routes.MapPost("/preflight", (PreflightRequest request, CaptureService captures, CancellationToken cancellationToken) =>
            ExecuteCaptureAsync(() => captures.PreflightAsync(request, cancellationToken)))
            .WithMetadata(new RequestSizeLimitAttribute(MaxPreflightBodyBytes));
        routes.MapPost("/webpage", (WebpageCaptureRequest request, CaptureService captures, CancellationToken cancellationToken) =>
            ExecuteCaptureAsync(() => captures.SaveWebpageAsync(request, cancellationToken)))
            .WithMetadata(new RequestSizeLimitAttribute(MaxCaptureBodyBytes));
        routes.MapPost("/image", (ImageCaptureRequest request, CaptureService captures, CancellationToken cancellationToken) =>
            ExecuteCaptureAsync(() => captures.SaveImageAsync(request, cancellationToken)))
            .WithMetadata(new RequestSizeLimitAttribute(MaxCaptureBodyBytes));
    }

    /// <summary>Maps bare URL fetch only for the existing local Development route guard.</summary>
    internal static void MapDevelopmentUrlCapture(this WebApplication app) =>
        app.MapPost("/api/ingest/url", (BareUrlRequest request, BareUrlCaptureService captures, CancellationToken cancellationToken) =>
            ExecuteCaptureAsync(() => captures.SaveAsync(request.Url, cancellationToken)))
            .WithMetadata(new RequestSizeLimitAttribute(MaxUrlBodyBytes));

    /// <summary>Checks endpoint metadata so unrelated ingestion routes never inherit the Bearer policy.</summary>
    private static bool IsDeviceCaptureRoute(HttpContext context) =>
        context.GetEndpoint()?.Metadata.GetMetadata<DeviceCaptureRoute>() is not null;

    /// <summary>Allows only explicit, credential-free, unforwarded loopback Development capture.</summary>
    private static bool CanUseLocalCapture(HttpContext context, bool isLocalDevelopmentEnabled) => isLocalDevelopmentEnabled &&
        LocalDevelopmentEndpoints.IsLoopbackRequest(context) && !context.Request.Headers.ContainsKey("Authorization") &&
        !context.Request.Headers.ContainsKey("Forwarded") && !context.Request.Headers.ContainsKey("X-Forwarded-Proto") &&
        !context.Request.Headers.ContainsKey("X-Forwarded-For") && !context.Request.Headers.ContainsKey("X-Forwarded-Host");

    /// <summary>Marks the exact endpoints that accept a capture-scoped Device Token.</summary>
    private sealed class DeviceCaptureRoute;

    /// <summary>Converts expected input and reference failures into HTTP problems.</summary>
    internal static async Task<IResult> ExecuteCaptureAsync<T>(Func<Task<T>> action)
    {
        try
        {
            return Results.Ok(await action());
        }
        catch (CaptureRejectedException exception)
        {
            return Results.Problem(statusCode: exception.IsConflict ? StatusCodes.Status409Conflict : StatusCodes.Status400BadRequest,
                detail: exception.Message);
        }
        catch (UrlCaptureException exception)
        {
            return Results.Problem(statusCode: exception.Failure switch
            {
                UrlCaptureFailure.Rejected => StatusCodes.Status400BadRequest,
                UrlCaptureFailure.Upstream => StatusCodes.Status502BadGateway,
                _ => StatusCodes.Status503ServiceUnavailable,
            }, detail: exception.Message);
        }
    }

    /// <summary>The only caller-supplied input to a server-side Vault save.</summary>
    internal sealed record BareUrlRequest(string? Url);
}
