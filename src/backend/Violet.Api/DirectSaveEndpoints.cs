using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Violet.Infrastructure.Ingestion;
using Violet.Infrastructure.UrlCapture;

namespace Violet.Api;

/// <summary>
/// Maps the owner's direct Vault saves inside the workspace route group. The group filter checks HTTPS, the exact Origin and the
/// live session within the shared auth permit, then runs these handlers outside it under <see cref="CaptureDeadline" />, so a
/// slow fetch or upload cannot hold back other workspace requests.
/// </summary>
internal static class DirectSaveEndpoints
{
    /// <summary>Covers the bare URL capture's own 28-second limit and a full-size image upload.</summary>
    internal static readonly TimeSpan CaptureDeadline = TimeSpan.FromSeconds(30);

    private const int MaxUrlBodyBytes = 32 * 1024;
    private static readonly SemaphoreSlim ImageSlots = new(2, 2);

    /// <summary>Marks both routes so the workspace filter applies the capture deadline outside its permit.</summary>
    internal static void MapDirectSave(this RouteGroupBuilder routes)
    {
        var save = routes.MapGroup("/library/save").WithMetadata(new DirectSaveRoute());
        save.MapPost("/url", SaveUrlAsync).WithMetadata(new RequestSizeLimitAttribute(MaxUrlBodyBytes));
        save.MapPost("/image", SaveImageAsync).WithMetadata(new RequestSizeLimitAttribute(CaptureService.MaxImageBytes));
    }

    /// <summary>Checks whether the current endpoint is a direct save route.</summary>
    internal static bool IsDirectSave(HttpContext context) => context.GetEndpoint()?.Metadata.GetMetadata<DirectSaveRoute>() is not null;

    /// <summary>Fetches a public page on the server through the bare URL capture policy and archives it to Vault.</summary>
    private static async Task<IResult> SaveUrlAsync(HttpContext context, BareUrlCaptureService captures)
    {
        IngestionEndpoints.BareUrlRequest request;
        try
        {
            request = await OwnerAuthEndpoints.ReadJsonAsync<IngestionEndpoints.BareUrlRequest>(context, MaxUrlBodyBytes);
        }
        catch (BadHttpRequestException exception)
        {
            return Results.StatusCode(exception.StatusCode);
        }
        catch (JsonException)
        {
            return Results.BadRequest();
        }
        return await IngestionEndpoints.ExecuteCaptureAsync(() => captures.SaveAsync(request.Url, context.RequestAborted));
    }

    /// <summary>Saves one raw JPEG, PNG, WebP, or GIF to Vault after checking its bytes against its Content-Type.</summary>
    private static async Task<IResult> SaveImageAsync(HttpContext context, CaptureService captures)
    {
        var request = context.Request;
        if (RawImageBody.ReadMimeType(request) is not { } mimeType)
        {
            return Results.Problem(statusCode: StatusCodes.Status415UnsupportedMediaType,
                detail: "Send raw JPEG, PNG, WebP, or GIF bytes with the matching Content-Type and no Content-Encoding.");
        }
        if (request.ContentLength > CaptureService.MaxImageBytes)
        {
            return UploadTooLarge();
        }
        var cancellationToken = context.RequestAborted;
        if (!await ImageSlots.WaitAsync(0, cancellationToken))
        {
            return OwnerAuthResponses.TooManyRequests(context, TimeSpan.FromSeconds(1));
        }
        try
        {
            var upload = await RawImageBody.ReadAsync(request, CaptureService.MaxImageBytes, cancellationToken);
            if (upload.Status == RawImageReadStatus.TooLarge)
            {
                return UploadTooLarge();
            }
            if (upload.Status == RawImageReadStatus.Incomplete)
            {
                return Results.Problem(statusCode: StatusCodes.Status400BadRequest, detail: "Send a nonempty, complete image.");
            }
            var bytes = upload.Bytes!.Length == upload.Length ? upload.Bytes : upload.Bytes[..upload.Length];
            return await IngestionEndpoints.ExecuteCaptureAsync(() => captures.SaveUploadedImageAsync(bytes, mimeType, cancellationToken));
        }
        finally
        {
            ImageSlots.Release();
        }
    }

    /// <summary>Reports the per-image capture limit for both declared and streamed bodies.</summary>
    private static IResult UploadTooLarge() => Results.Problem(statusCode: StatusCodes.Status413PayloadTooLarge,
        detail: "The image must be at most 16 MiB.");

    /// <summary>Marks the routes that run outside the workspace auth permit.</summary>
    private sealed class DirectSaveRoute;
}
