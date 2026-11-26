using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Violet.Infrastructure.Curation;
using static Violet.Api.CurationInput;

namespace Violet.Api;

/// <summary>Maps the owner's promotion and tag changes for one item inside the workspace route group.</summary>
internal static class OwnerCurationEndpoints
{
    /// <summary>
    /// Relies on the workspace filter for HTTPS, the exact Origin on every write, the live session and the deadline. The routes
    /// live under <c>/api/library/items</c> so they never collide with the local Development routes under <c>/api/items</c>.
    /// </summary>
    internal static void MapOwnerCuration(this RouteGroupBuilder routes)
    {
        var items = routes.MapGroup("/library/items/{itemId:guid}").WithMetadata(new RequestSizeLimitAttribute(MaxBodyBytes));
        items.MapPut("/promote", async (Guid itemId, HttpContext context, CurationService curation) =>
            NoContentOrNotFound(await curation.PromoteAsync(itemId, context.RequestAborted)));
        items.MapPost("/tags/manual", AddManualTagAsync);
        items.MapPut("/tags/ai/{tagId:guid}/accept", async (Guid itemId, Guid tagId, HttpContext context, CurationService curation) =>
            NoContentOrNotFound(await curation.AcceptAiTagAsync(itemId, tagId, context.RequestAborted)));
        items.MapDelete("/tags/{source}/{tagId:guid}", async (Guid itemId, string source, Guid tagId, HttpContext context, CurationService curation) =>
            ParseTagSource(source) is { } tagSource
                ? NoContentOrNotFound(await curation.RemoveTagAsync(itemId, tagId, tagSource, context.RequestAborted)) : InvalidTagSource());
    }

    /// <summary>Reads the bounded JSON body only after the workspace filter has checked the session.</summary>
    private static async Task<IResult> AddManualTagAsync(Guid itemId, HttpContext context, CurationService curation)
    {
        NameRequest request;
        try
        {
            request = await OwnerAuthEndpoints.ReadJsonAsync<NameRequest>(context, MaxBodyBytes);
        }
        catch (BadHttpRequestException exception)
        {
            return Results.StatusCode(exception.StatusCode);
        }
        catch (JsonException)
        {
            return Results.BadRequest();
        }
        return NormalizeName(request.Name) is { } name
            ? NoContentOrNotFound(await curation.AddManualTagAsync(itemId, name, context.RequestAborted)) : InvalidName();
    }
}
