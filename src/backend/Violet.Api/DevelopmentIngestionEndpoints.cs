using System.Net;
using Microsoft.AspNetCore.Mvc;
using Violet.Infrastructure.Ingestion;

namespace Violet.Api;

/// <summary>Registers the local capture API until owner authentication is available.</summary>
internal static class DevelopmentIngestionEndpoints
{
    private const string RoutePrefix = "/api/ingest";
    private const int MaxPreflightBodyBytes = 128 * 1024;
    private const int MaxCaptureBodyBytes = 64 * 1024 * 1024;

    /// <summary>Maps explicitly enabled development routes and checks the peer before binding JSON.</summary>
    internal static void MapDevelopmentIngestion(this WebApplication app)
    {
        if (!app.Environment.IsDevelopment() || !app.Configuration.GetValue<bool>("Ingestion:EnableDevelopmentEndpoints") ||
            string.Equals(app.Configuration["ForwardedHeaders_Enabled"], "true", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        app.Use(async (context, next) =>
        {
            if (context.Request.Path.StartsWithSegments(RoutePrefix, StringComparison.OrdinalIgnoreCase) &&
                (context.Connection.RemoteIpAddress is not { } peer || !IsLoopback(peer) || !IsLoopbackHost(context.Request.Host.Host)))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            await next(context);
        });

        var routes = app.MapGroup(RoutePrefix);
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

    /// <summary>Accepts only a loopback Host value, even when the peer itself is local.</summary>
    private static bool IsLoopbackHost(string host) => string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) ||
        (IPAddress.TryParse(host, out var address) && IsLoopback(address));

    /// <summary>Recognizes IPv4 peers reported by a dual-stack IPv6 socket.</summary>
    private static bool IsLoopback(IPAddress address) => IPAddress.IsLoopback(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address);

    /// <summary>Converts expected input and reference failures into HTTP problems.</summary>
    private static async Task<IResult> ExecuteCaptureAsync<T>(Func<Task<T>> action)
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
    }
}
