using Microsoft.AspNetCore.Mvc;
using Violet.Infrastructure.Ingestion;
using Violet.Infrastructure.UrlCapture;

namespace Violet.Api;

/// <summary>Registers the local capture API until owner authentication is available.</summary>
internal static class DevelopmentIngestionEndpoints
{
    private const int MaxUrlBodyBytes = 32 * 1024;
    private const int MaxPreflightBodyBytes = 128 * 1024;
    private const int MaxCaptureBodyBytes = 64 * 1024 * 1024;

    /// <summary>Maps capture routes behind the shared local Development guard.</summary>
    internal static void MapDevelopmentIngestion(this WebApplication app)
    {
        var routes = app.MapGroup("/api/ingest");
        routes.MapPost("/preflight", (PreflightRequest request, CaptureService captures, CancellationToken cancellationToken) =>
            ExecuteCaptureAsync(() => captures.PreflightAsync(request, cancellationToken)))
            .WithMetadata(new RequestSizeLimitAttribute(MaxPreflightBodyBytes));
        routes.MapPost("/webpage", (WebpageCaptureRequest request, CaptureService captures, CancellationToken cancellationToken) =>
            ExecuteCaptureAsync(() => captures.SaveWebpageAsync(request, cancellationToken)))
            .WithMetadata(new RequestSizeLimitAttribute(MaxCaptureBodyBytes));
        routes.MapPost("/url", (BareUrlRequest request, BareUrlCaptureService captures, CancellationToken cancellationToken) =>
            ExecuteCaptureAsync(() => captures.SaveAsync(request.Url, cancellationToken)))
            .WithMetadata(new RequestSizeLimitAttribute(MaxUrlBodyBytes));
        routes.MapPost("/image", (ImageCaptureRequest request, CaptureService captures, CancellationToken cancellationToken) =>
            ExecuteCaptureAsync(() => captures.SaveImageAsync(request, cancellationToken)))
            .WithMetadata(new RequestSizeLimitAttribute(MaxCaptureBodyBytes));
    }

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
    private sealed record BareUrlRequest(string? Url);
}
