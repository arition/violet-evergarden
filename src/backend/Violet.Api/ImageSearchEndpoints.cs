using Microsoft.AspNetCore.Mvc;
using Microsoft.Net.Http.Headers;
using Violet.Infrastructure.Persistence.Entities;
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
        if (!TryParseFilter(context.Request.Query, out var filter))
        {
            return InvalidFilter();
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
        if (!TryParseFilter(request.Query, out var filter))
        {
            return InvalidFilter();
        }
        if (!MediaTypeHeaderValue.TryParse(request.ContentType, out var contentType) ||
            contentType.MediaType.Value is not { } mimeType ||
            mimeType.ToLowerInvariant() is not ("image/jpeg" or "image/png" or "image/webp" or "image/gif") ||
            request.Headers.ContentEncoding.Count != 0)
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
            // Reserve one extra byte for a body with no declared length so an exact-limit upload can pass.
            var uploadBytes = new byte[request.ContentLength is { } declaredLength ? (int)declaredLength : MaxUploadBytes + 1];
            var byteCount = await request.Body.ReadAtLeastAsync(uploadBytes, uploadBytes.Length, throwOnEndOfStream: false, cancellationToken);
            if (byteCount > MaxUploadBytes)
            {
                return UploadTooLarge();
            }
            if (byteCount == 0 || request.ContentLength is { } expectedLength && byteCount != expectedLength)
            {
                return IncompleteImage();
            }
            return Results.Ok(await search.FindUploadedAsync(uploadBytes, byteCount, mimeType, filter, cancellationToken));
        }
        catch (BadHttpRequestException exception) when (exception.StatusCode == StatusCodes.Status413PayloadTooLarge)
        {
            return UploadTooLarge();
        }
        catch (BadHttpRequestException exception) when (exception.StatusCode == StatusCodes.Status400BadRequest)
        {
            return IncompleteImage();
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

    /// <summary>Parses one value per filter using the workspace's tier and media names.</summary>
    private static bool TryParseFilter(IQueryCollection query, out ImageSearchFilter filter)
    {
        filter = new(null, null, false);
        var tiers = query["tier"];
        var media = query["media"];
        var tier = tiers.Count == 0 ? "All" : tiers[0];
        var kind = media.Count == 0 ? "Everything" : media[0];
        if (tiers.Count > 1 || media.Count > 1 || tier is not ("All" or "Vault" or "Stream" or "Favorites") ||
            kind is not ("Everything" or "Webpages" or "Images"))
        {
            return false;
        }
        filter = new ImageSearchFilter(tier switch { "Vault" => StorageTier.Vault, "Stream" => StorageTier.Stream, _ => null },
            kind switch { "Webpages" => ItemKind.Webpage, "Images" => ItemKind.Image, _ => null }, IsFavoritesOnly: tier == "Favorites");
        return true;
    }

    /// <summary>Describes the accepted filter values without echoing input.</summary>
    private static IResult InvalidFilter() => Results.Problem(statusCode: StatusCodes.Status400BadRequest,
        detail: "Use tier=All|Vault|Stream|Favorites and media=Everything|Webpages|Images, each at most once.");

    /// <summary>Reports an empty or truncated upload body.</summary>
    private static IResult IncompleteImage() => Results.Problem(statusCode: StatusCodes.Status400BadRequest,
        detail: "Send a nonempty, complete image.");

    /// <summary>Reports the encoded byte cap for both known-length and streamed bodies.</summary>
    private static IResult UploadTooLarge() => Results.Problem(statusCode: StatusCodes.Status413PayloadTooLarge,
        detail: "The query image must be at most 8 MiB.");
}
