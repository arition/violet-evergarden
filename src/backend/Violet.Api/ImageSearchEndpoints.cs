using Microsoft.AspNetCore.Mvc;
using Violet.Infrastructure.Search;

namespace Violet.Api;

/// <summary>Maps stored-image similarity and ephemeral reverse image searches inside the owner workspace.</summary>
internal static class ImageSearchEndpoints
{
    private const int MaxUploadBytes = 8 * 1024 * 1024;
    private static readonly SemaphoreSlim UploadSlot = new(1, 1);

    /// <summary>Uses the workspace filter to authenticate both routes before the upload body is read.</summary>
    internal static void MapImageSearch(this RouteGroupBuilder routes)
    {
        routes.MapGet("/items/{id:guid}/similar", FindSimilarAsync);
        routes.MapPost("/search/image", FindUploadedAsync).WithMetadata(new RequestSizeLimitAttribute(MaxUploadBytes));
    }

    /// <summary>Accepts an optional asset selection for images displayed on a webpage hit.</summary>
    private static async Task<IResult> FindSimilarAsync(Guid id, HttpContext context, ImageSearch search)
    {
        if (!WorkspaceFilterQuery.TryParse(context.Request.Query, out var filter))
        {
            return WorkspaceFilterQuery.Invalid();
        }
        var assetIds = context.Request.Query["assetId"];
        Guid? assetId = null;
        if (assetIds.Count != 0)
        {
            if (assetIds.Count != 1 || !Guid.TryParseExact(assetIds[0], "D", out var parsedId))
            {
                return Results.Problem(statusCode: StatusCodes.Status400BadRequest, detail: "assetId must be a single UUID.");
            }
            assetId = parsedId;
        }
        var hits = await search.FindSimilarAsync(id, assetId, filter, context.RequestAborted);
        return hits is null ? Results.NotFound() : Results.Ok(hits);
    }

    /// <summary>Reads a single raster into memory without form buffering, temporary files, or external requests.</summary>
    private static async Task<IResult> FindUploadedAsync(HttpContext context, ImageSearch search)
    {
        var request = context.Request;
        if (!WorkspaceFilterQuery.TryParse(request.Query, out var filter))
        {
            return WorkspaceFilterQuery.Invalid();
        }
        if (RawImageBody.ReadMimeType(request) is not { } mimeType)
        {
            return Results.Problem(statusCode: StatusCodes.Status415UnsupportedMediaType,
                detail: "Send raw JPEG, PNG, WebP, or GIF bytes with the matching Content-Type and no Content-Encoding.");
        }
        if (request.ContentLength > MaxUploadBytes)
        {
            return UploadTooLarge();
        }
        var cancellationToken = context.RequestAborted;
        if (!await UploadSlot.WaitAsync(0, cancellationToken))
        {
            return OwnerAuthResponses.TooManyRequests(context, TimeSpan.FromSeconds(1));
        }
        try
        {
            var upload = await RawImageBody.ReadAsync(request, MaxUploadBytes, cancellationToken);
            return upload.Status switch
            {
                RawImageReadStatus.TooLarge => UploadTooLarge(),
                RawImageReadStatus.Incomplete => IncompleteImage(),
                _ => Results.Ok(await search.FindUploadedAsync(upload.Bytes!, upload.Length, mimeType, filter, cancellationToken)),
            };
        }
        catch (InvalidDataException)
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest,
                detail: "Send a decodable image matching its Content-Type, with at most 8 million pixels and 8192 pixels per edge.");
        }
        finally
        {
            UploadSlot.Release();
        }
    }

    /// <summary>Reports an empty or truncated upload body.</summary>
    private static IResult IncompleteImage() => Results.Problem(statusCode: StatusCodes.Status400BadRequest,
        detail: "Send a nonempty, complete image.");

    /// <summary>Reports the encoded byte cap for both known-length and streamed bodies.</summary>
    private static IResult UploadTooLarge() => Results.Problem(statusCode: StatusCodes.Status413PayloadTooLarge,
        detail: "The query image must be at most 8 MiB.");
}
