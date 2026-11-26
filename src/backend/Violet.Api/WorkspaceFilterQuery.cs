using Violet.Infrastructure.Persistence.Entities;
using Violet.Infrastructure.Search;

namespace Violet.Api;

/// <summary>Reads the workspace's <c>tier</c> and <c>media</c> query values for image search and library browsing.</summary>
internal static class WorkspaceFilterQuery
{
    /// <summary>Parses one value per filter using the workspace's tier and media names.</summary>
    internal static bool TryParse(IQueryCollection query, out WorkspaceFilter filter)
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
        filter = new WorkspaceFilter(tier switch { "Vault" => StorageTier.Vault, "Stream" => StorageTier.Stream, _ => null },
            kind switch { "Webpages" => ItemKind.Webpage, "Images" => ItemKind.Image, _ => null }, IsFavoritesOnly: tier == "Favorites");
        return true;
    }

    /// <summary>Describes the accepted filter values without echoing input.</summary>
    internal static IResult Invalid() => Results.Problem(statusCode: StatusCodes.Status400BadRequest,
        detail: "Use tier=All|Vault|Stream|Favorites and media=Everything|Webpages|Images, each at most once.");
}
