using Violet.Infrastructure.Persistence.Entities;

namespace Violet.Api;

/// <summary>Request shapes, limits and replies shared by the owner and local Development curation routes.</summary>
internal static class CurationInput
{
    /// <summary>Largest curation request body, in bytes.</summary>
    internal const int MaxBodyBytes = 8 * 1024;

    private const int MaxNameChars = 256;

    /// <summary>Returns 204 when the target existed or 404 when it was missing.</summary>
    internal static IResult NoContentOrNotFound(bool targetFound) => targetFound ? Results.NoContent() : Results.NotFound();

    /// <summary>Trims labels and rejects values that are blank, oversized, or invalid in PostgreSQL text.</summary>
    internal static string? NormalizeName(string? name) => name?.Trim() is { Length: > 0 and <= MaxNameChars } trimmed && !trimmed.Contains('\0')
        ? trimmed : null;

    /// <summary>Explains the constraints shared by collection and tag names.</summary>
    internal static IResult InvalidName() => Results.Problem(statusCode: StatusCodes.Status400BadRequest,
        detail: $"A non-blank name of at most {MaxNameChars} characters is required; null characters are not allowed.");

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

    /// <summary>A collection or manual tag label supplied by the owner.</summary>
    internal sealed record NameRequest(string? Name);
}
