using Microsoft.AspNetCore.Mvc;
using Violet.Infrastructure.Curation;
using static Violet.Api.CurationInput;

namespace Violet.Api;

/// <summary>Registers local Development curation routes behind the loopback guard.</summary>
internal static class DevelopmentCurationEndpoints
{
    /// <summary>Maps item curation and collection management behind the shared guard.</summary>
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

        var collections = app.MapGroup("/api/collections").WithMetadata(new RequestSizeLimitAttribute(MaxBodyBytes));
        collections.MapGet("", async (CurationService curation, CancellationToken cancellationToken) => Results.Ok(await curation.ListCollectionsAsync(cancellationToken)));
        collections.MapPost("", async (NameRequest request, CurationService curation, CancellationToken cancellationToken) =>
        {
            if (NormalizeName(request.Name) is not { } name)
            {
                return InvalidName();
            }
            var collection = await curation.CreateCollectionAsync(name, cancellationToken);
            return Results.Created($"/api/collections/{collection.Id}", collection);
        });
        collections.MapGet("/{collectionId:guid}", async (Guid collectionId, CurationService curation, CancellationToken cancellationToken) =>
            await curation.GetCollectionAsync(collectionId, cancellationToken) is { } collection ? Results.Ok(collection) : Results.NotFound());
        collections.MapPut("/{collectionId:guid}", async (Guid collectionId, NameRequest request, CurationService curation, CancellationToken cancellationToken) =>
            NormalizeName(request.Name) is { } name ? NoContentOrNotFound(await curation.RenameCollectionAsync(collectionId, name, cancellationToken)) : InvalidName());
        collections.MapDelete("/{collectionId:guid}", async (Guid collectionId, CurationService curation, CancellationToken cancellationToken) =>
            NoContentOrNotFound(await curation.DeleteCollectionAsync(collectionId, cancellationToken)));
        collections.MapPut("/{collectionId:guid}/items/{itemId:guid}", async (Guid collectionId, Guid itemId, CurationService curation, CancellationToken cancellationToken) =>
            NoContentOrNotFound(await curation.SetMembershipAsync(collectionId, itemId, isMember: true, cancellationToken)));
        collections.MapDelete("/{collectionId:guid}/items/{itemId:guid}", async (Guid collectionId, Guid itemId, CurationService curation, CancellationToken cancellationToken) =>
            NoContentOrNotFound(await curation.SetMembershipAsync(collectionId, itemId, isMember: false, cancellationToken)));
    }

    /// <summary>The owner's new favorite setting.</summary>
    private sealed record FavoriteRequest(bool? IsFavorite);
}
