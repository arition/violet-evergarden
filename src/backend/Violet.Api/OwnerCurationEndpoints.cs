using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Violet.Infrastructure.Curation;
using Violet.Infrastructure.Ingestion;
using Violet.Infrastructure.Library;
using static Violet.Api.CurationInput;

namespace Violet.Api;

/// <summary>Maps the owner's item and collection changes inside the workspace route group.</summary>
internal static class OwnerCurationEndpoints
{
    /// <summary>Most collection IDs one membership change may name across <c>addTo</c> and <c>removeFrom</c>.</summary>
    internal const int MaxCollectionChanges = 100;

    // Even if every character is escaped as six JSON bytes, a 10,000-character note must fit.
    private const int MaxNotesBodyBytes = 64 * 1024;

    /// <summary>
    /// Relies on the workspace filter for HTTPS, the exact Origin on every write, the live session and the deadline. The routes
    /// live under <c>/api/library</c> so they never collide with the local Development routes under <c>/api/items</c>.
    /// </summary>
    internal static void MapOwnerCuration(this RouteGroupBuilder routes)
    {
        var items = routes.MapGroup("/library/items/{itemId:guid}").WithMetadata(new RequestSizeLimitAttribute(MaxBodyBytes));
        items.MapPut("/promote", async (Guid itemId, HttpContext context, CurationService curation) =>
            NoContentOrNotFound(await curation.PromoteAsync(itemId, context.RequestAborted)));
        items.MapPut("/favorite", (Guid itemId, HttpContext context, CurationService curation) =>
            WithJsonBodyAsync<FavoriteRequest>(context, request => SetFavoriteAsync(itemId, request, curation, context.RequestAborted)));
        items.MapPut("/notes", (Guid itemId, HttpContext context, CurationService curation) =>
            WithJsonBodyAsync<NotesRequest>(context, async request =>
            {
                if (request.Notes is null)
                {
                    return Results.BadRequest();
                }
                try
                {
                    return NoContentOrNotFound(await curation.SetNotesAsync(itemId, request.Notes, context.RequestAborted));
                }
                catch (CaptureRejectedException exception)
                {
                    return Results.Problem(statusCode: StatusCodes.Status400BadRequest, detail: exception.Message);
                }
            }, MaxNotesBodyBytes)).WithMetadata(new RequestSizeLimitAttribute(MaxNotesBodyBytes));
        items.MapPost("/tags/manual", (Guid itemId, HttpContext context, CurationService curation) =>
            WithJsonBodyAsync<NameRequest>(context, async request => NormalizeName(request.Name) is { } name
                ? NoContentOrNotFound(await curation.AddManualTagAsync(itemId, name, context.RequestAborted)) : InvalidName()));
        items.MapPut("/tags/ai/{tagId:guid}/accept", async (Guid itemId, Guid tagId, HttpContext context, CurationService curation) =>
            NoContentOrNotFound(await curation.AcceptAiTagAsync(itemId, tagId, context.RequestAborted)));
        items.MapDelete("/tags/{source}/{tagId:guid}", async (Guid itemId, string source, Guid tagId, HttpContext context, CurationService curation) =>
            ParseTagSource(source) is { } tagSource
                ? NoContentOrNotFound(await curation.RemoveTagAsync(itemId, tagId, tagSource, context.RequestAborted)) : InvalidTagSource());
        items.MapPost("/collections", (Guid itemId, HttpContext context, CurationService curation) =>
            WithJsonBodyAsync<CollectionChangesRequest>(context, request => ChangeCollectionsAsync(itemId, request, context, curation)));

        var collections = routes.MapGroup("/library/collections").WithMetadata(new RequestSizeLimitAttribute(MaxBodyBytes));
        collections.MapPost("", (HttpContext context, CurationService curation) =>
            WithJsonBodyAsync<NameRequest>(context, async request =>
            {
                if (NormalizeName(request.Name) is not { } name)
                {
                    return InvalidName();
                }
                var collection = await curation.CreateCollectionAsync(name, context.RequestAborted);
                return Results.Created((string?)null, new LibraryFacet(collection.Id, collection.Name, 0));
            }));
        collections.MapPut("/{collectionId:guid}", (Guid collectionId, HttpContext context, CurationService curation) =>
            WithJsonBodyAsync<NameRequest>(context, async request => NormalizeName(request.Name) is { } name
                ? NoContentOrNotFound(await curation.RenameCollectionAsync(collectionId, name, context.RequestAborted)) : InvalidName()));
        collections.MapDelete("/{collectionId:guid}", async (Guid collectionId, HttpContext context, CurationService curation) =>
            NoContentOrNotFound(await curation.DeleteCollectionAsync(collectionId, context.RequestAborted)));
    }

    /// <summary>
    /// Rejects an empty, oversized, or contradictory change before applying it. A missing item or collection to add to returns 404
    /// without changing any memberships.
    /// </summary>
    private static async Task<IResult> ChangeCollectionsAsync(Guid itemId, CollectionChangesRequest request, HttpContext context,
        CurationService curation)
    {
        var addTo = request.AddTo ?? [];
        var removeFrom = request.RemoveFrom ?? [];
        if (addTo.Length + removeFrom.Length is 0 or > MaxCollectionChanges || addTo.Intersect(removeFrom).Any())
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, detail:
                $"Name 1 to {MaxCollectionChanges} collection IDs across addTo and removeFrom, with no ID in both.");
        }
        return NoContentOrNotFound(await curation.ChangeCollectionsAsync(itemId, addTo, removeFrom, context.RequestAborted));
    }

    /// <summary>Reads the bounded JSON body only after the workspace filter has checked the session, then runs the handler.</summary>
    private static async Task<IResult> WithJsonBodyAsync<T>(HttpContext context, Func<T, Task<IResult>> handle,
        int maxBodyBytes = MaxBodyBytes) where T : class
    {
        T request;
        try
        {
            request = await OwnerAuthEndpoints.ReadJsonAsync<T>(context, maxBodyBytes);
        }
        catch (BadHttpRequestException exception)
        {
            return Results.StatusCode(exception.StatusCode);
        }
        catch (JsonException)
        {
            return Results.BadRequest();
        }
        return await handle(request);
    }

    /// <summary>Plain text to replace the saved notes. Only an explicit blank string clears them.</summary>
    private sealed record NotesRequest(string? Notes);

    /// <summary>Collections to add an item to and remove it from. Either list may be omitted.</summary>
    private sealed record CollectionChangesRequest(Guid[]? AddTo, Guid[]? RemoveFrom);
}
