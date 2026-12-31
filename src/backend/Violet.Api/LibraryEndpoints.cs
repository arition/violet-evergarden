using System.Globalization;
using Microsoft.Extensions.Primitives;
using Violet.Infrastructure.Library;

namespace Violet.Api;

/// <summary>Maps the read-only library listing, single-item reads, the collection list, and the collection and tag summary inside the owner workspace.</summary>
internal static class LibraryEndpoints
{
    /// <summary>Relies on the workspace filter for the origin check, live session and deadline.</summary>
    internal static void MapLibraryReads(this RouteGroupBuilder routes)
    {
        routes.MapGet("/library/items", ListItemsAsync);
        routes.MapGet("/library/items/{id:guid}", async (Guid id, HttpContext context, LibraryBrowser library) =>
            await library.FindAsync(id, context.RequestAborted) is { } item ? Results.Ok(item) : Results.NotFound());
        routes.MapGet("/library/facets", async (HttpContext context, LibraryBrowser library) =>
            Results.Ok(await library.ReadFacetsAsync(context.RequestAborted)));
        routes.MapGet("/library/collections", ListCollectionsAsync);
    }

    /// <summary>Reads a page of collections without changing the array returned to existing clients.</summary>
    private static async Task<IResult> ListCollectionsAsync(HttpContext context, LibraryBrowser library)
    {
        var offsets = context.Request.Query["offset"];
        var offset = 0;
        if (offsets.Count > 1 || offsets.Count == 1 && !int.TryParse(offsets[0], NumberStyles.None, CultureInfo.InvariantCulture, out offset))
        {
            return Invalid("offset must be a single non-negative whole number.");
        }
        return Results.Ok(await library.ListCollectionsAsync(offset, context.RequestAborted));
    }

    /// <summary>Validates every query value before reading a page. An unknown collection or tag yields an empty page.</summary>
    private static async Task<IResult> ListItemsAsync(HttpContext context, LibraryBrowser library)
    {
        var query = context.Request.Query;
        if (!WorkspaceFilterQuery.TryParse(query, out var filter))
        {
            return WorkspaceFilterQuery.Invalid();
        }
        if (!TryParseOptionalId(query["collection"], out var collectionId) || !TryParseOptionalId(query["tag"], out var tagId) ||
            collectionId is not null && tagId is not null)
        {
            return Invalid("Use at most one collection or tag, as a single UUID.");
        }
        var cursors = query["cursor"];
        LibraryCursor? after = null;
        if (cursors.Count > 1 || cursors.Count == 1 && !LibraryCursor.TryParse(cursors[0], out after))
        {
            return Invalid("Send back a single cursor exactly as a previous page returned it.");
        }
        var limits = query["limit"];
        var limit = LibraryBrowser.DefaultPageSize;
        if (limits.Count > 1 || limits.Count == 1 && (!int.TryParse(limits[0], NumberStyles.None, CultureInfo.InvariantCulture, out limit) ||
            limit is < 1 or > LibraryBrowser.MaxPageSize))
        {
            return Invalid($"limit must be a single whole number from 1 to {LibraryBrowser.MaxPageSize}.");
        }
        return Results.Ok(await library.ListAsync(filter, new LibraryScope(collectionId, tagId), after, limit, context.RequestAborted));
    }

    /// <summary>Accepts no value or one hyphenated UUID.</summary>
    private static bool TryParseOptionalId(StringValues values, out Guid? id)
    {
        id = null;
        if (values.Count == 0)
        {
            return true;
        }
        if (values.Count != 1 || !Guid.TryParseExact(values[0], "D", out var parsed))
        {
            return false;
        }
        id = parsed;
        return true;
    }

    /// <summary>Reports a rejected query value without echoing it.</summary>
    private static IResult Invalid(string detail) => Results.Problem(statusCode: StatusCodes.Status400BadRequest, detail: detail);
}
