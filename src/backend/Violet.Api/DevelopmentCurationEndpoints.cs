using Microsoft.AspNetCore.Mvc;
using Violet.Infrastructure.Curation;
using static Violet.Api.CurationInput;

namespace Violet.Api;

/// <summary>Registers local Development curation routes behind the loopback guard.</summary>
internal static class DevelopmentCurationEndpoints
{
    /// <summary>
    /// Maps ownerless item curation behind the shared guard. Collections are managed only through the owner routes in
    /// <see cref="OwnerCurationEndpoints" />.
    /// </summary>
    internal static void MapDevelopmentCuration(this WebApplication app)
    {
        var items = app.MapGroup("/api/items/{itemId:guid}").WithMetadata(new RequestSizeLimitAttribute(MaxBodyBytes));
        items.MapGet("/curation", async (Guid itemId, CurationService curation, CancellationToken cancellationToken) =>
            await curation.GetItemAsync(itemId, cancellationToken) is { } item ? Results.Ok(item) : Results.NotFound());
        items.MapPut("/promote", async (Guid itemId, CurationService curation, CancellationToken cancellationToken) =>
            NoContentOrNotFound(await curation.PromoteAsync(itemId, cancellationToken)));
        items.MapPut("/favorite", async (Guid itemId, FavoriteRequest request, CurationService curation, CancellationToken cancellationToken) =>
            request.IsFavorite is { } isFavorite ? NoContentOrNotFound(await curation.SetFavoriteAsync(itemId, isFavorite, cancellationToken)) :
                Results.Problem(statusCode: StatusCodes.Status400BadRequest, detail: "isFavorite is required."));
        items.MapPost("/tags/manual", async (Guid itemId, NameRequest request, CurationService curation, CancellationToken cancellationToken) =>
            NormalizeName(request.Name) is { } name ? NoContentOrNotFound(await curation.AddManualTagAsync(itemId, name, cancellationToken)) : InvalidName());
        items.MapPut("/tags/ai/{tagId:guid}/accept", async (Guid itemId, Guid tagId, CurationService curation, CancellationToken cancellationToken) =>
            NoContentOrNotFound(await curation.AcceptAiTagAsync(itemId, tagId, cancellationToken)));
        items.MapDelete("/tags/{source}/{tagId:guid}", async (Guid itemId, Guid tagId, string source, CurationService curation, CancellationToken cancellationToken) =>
            ParseTagSource(source) is { } tagSource
                ? NoContentOrNotFound(await curation.RemoveTagAsync(itemId, tagId, tagSource, cancellationToken)) : InvalidTagSource());
    }

    /// <summary>The owner's new favorite setting.</summary>
    private sealed record FavoriteRequest(bool? IsFavorite);
}
