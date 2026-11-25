using Microsoft.AspNetCore.Mvc;
using Violet.Infrastructure.Curation;
using Violet.Infrastructure.Persistence.Entities;

namespace Violet.Api;

/// <summary>Registers local curation routes until owner authentication is available.</summary>
internal static class DevelopmentCurationEndpoints
{
    private const int MaxBodyBytes = 8 * 1024;
    private const int MaxNameChars = 256;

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
            source switch
            {
                "ai" => NoContentOrNotFound(await curation.RemoveTagAsync(itemId, tagId, TagSource.Ai, cancellationToken)),
                "manual" => NoContentOrNotFound(await curation.RemoveTagAsync(itemId, tagId, TagSource.Manual, cancellationToken)),
                _ => Results.Problem(statusCode: StatusCodes.Status400BadRequest, detail: "Tag source must be manual or ai."),
            });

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

    /// <summary>Returns 204 when the target existed or 404 when it was missing.</summary>
    private static IResult NoContentOrNotFound(bool targetFound) => targetFound ? Results.NoContent() : Results.NotFound();

    /// <summary>Trims labels and rejects values that are blank, oversized, or invalid in PostgreSQL text.</summary>
    private static string? NormalizeName(string? name) => name?.Trim() is { Length: > 0 and <= MaxNameChars } trimmed && !trimmed.Contains('\0')
        ? trimmed : null;

    /// <summary>Explains the constraints shared by collection and tag names.</summary>
    private static IResult InvalidName() => Results.Problem(statusCode: StatusCodes.Status400BadRequest,
        detail: $"A non-blank name of at most {MaxNameChars} characters is required; null characters are not allowed.");

    /// <summary>The owner's new favorite setting.</summary>
    private sealed record FavoriteRequest(bool? IsFavorite);

    /// <summary>A collection or manual tag label supplied by the owner.</summary>
    private sealed record NameRequest(string? Name);
}
