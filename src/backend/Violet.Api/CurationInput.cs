using Violet.Infrastructure.Curation;
using Violet.Infrastructure.Persistence.Entities;

namespace Violet.Api;

/// <summary>Request shapes, limits and replies shared by the owner and local Development curation routes.</summary>
internal static class CurationInput
{
    /// <summary>Default curation request limit, in bytes. Notes use a larger limit.</summary>
    internal const int MaxBodyBytes = 8 * 1024;

    /// <summary>Returns 204 when the target existed or 404 when it was missing.</summary>
    internal static IResult NoContentOrNotFound(bool targetFound) => targetFound ? Results.NoContent() : Results.NotFound();

    /// <summary>Trims labels and rejects values that are blank, oversized, or invalid in PostgreSQL text.</summary>
    internal static string? NormalizeName(string? name) => CurationNames.Normalize(name);

    /// <summary>Explains the constraints shared by collection and tag names.</summary>
    internal static IResult InvalidName() => Results.Problem(statusCode: StatusCodes.Status400BadRequest,
        detail: $"A non-blank name of at most {CurationNames.MaxChars} characters is required; null characters are not allowed.");

    /// <summary>Reads the <c>manual</c> or <c>ai</c> route segment that names a tag assignment's provenance.</summary>
    internal static TagSource? ParseTagSource(string source) => source switch
    {
        "ai" => TagSource.Ai,
        "manual" => TagSource.Manual,
        _ => null,
    };

    /// <summary>Rejects a tag provenance segment other than <c>manual</c> or <c>ai</c>.</summary>
    internal static IResult InvalidTagSource() =>
        Results.Problem(statusCode: StatusCodes.Status400BadRequest, detail: "Tag source must be manual or ai.");

    /// <summary>Requires an explicit flag so an incomplete request cannot remove expiry protection.</summary>
    internal static async Task<IResult> SetFavoriteAsync(Guid itemId, FavoriteRequest request, CurationService curation,
        CancellationToken cancellationToken) => request.IsFavorite is { } isFavorite
            ? NoContentOrNotFound(await curation.SetFavoriteAsync(itemId, isFavorite, cancellationToken))
            : Results.Problem(statusCode: StatusCodes.Status400BadRequest, detail: "isFavorite is required.");

    /// <summary>The owner's new favorite setting.</summary>
    internal sealed record FavoriteRequest(bool? IsFavorite);

    /// <summary>A collection or manual tag label supplied by the owner.</summary>
    internal sealed record NameRequest(string? Name);
}
