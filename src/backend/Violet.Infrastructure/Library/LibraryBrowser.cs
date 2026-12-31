using System.Buffers.Text;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using NpgsqlTypes;
using Violet.Infrastructure.Curation;
using Violet.Infrastructure.Persistence;
using Violet.Infrastructure.Search;

namespace Violet.Infrastructure.Library;

/// <summary>Lists captures newest first, reads one capture, and summarizes the owner's collections and tags for the workspace.</summary>
public sealed partial class LibraryBrowser(VioletDbContext db)
{
    /// <summary>Page size used when the caller does not ask for one.</summary>
    public const int DefaultPageSize = 40;

    /// <summary>Largest page a caller may request.</summary>
    public const int MaxPageSize = 60;

    /// <summary>Longest excerpt returned for an item, in characters, including the trailing ellipsis.</summary>
    public const int MaxExcerptChars = 280;

    private const int MarkdownPrefixChars = 2000;
    private const int MaxListedCollections = 200;
    private const int MaxTagFacets = 100;

    /// <summary>
    /// Reads one page ordered by capture time and then ID, both descending. The extra row fetched past
    /// <paramref name="limit" /> only decides whether a next cursor exists.
    /// </summary>
    public async Task<LibraryPage> ListAsync(WorkspaceFilter filter, LibraryScope scope, LibraryCursor? after, int limit,
        CancellationToken cancellationToken)
    {
        var rows = await db.Database.SqlQueryRaw<LibraryRow>(ItemProjectionSql + """
            WHERE (@tier IS NULL OR i.tier = @tier)
                AND (@kind IS NULL OR i.kind = @kind)
                AND (NOT @favorites_only OR i.is_favorite)
                AND (@collection_id IS NULL OR EXISTS (
                    SELECT 1 FROM collection_items m WHERE m.collection_id = @collection_id AND m.item_id = i.id))
                AND (@tag_id IS NULL OR EXISTS (
                    SELECT 1 FROM item_tags t WHERE t.tag_id = @tag_id AND t.item_id = i.id))
                AND (@after_captured_at IS NULL OR (i.captured_at, i.id) < (@after_captured_at, @after_id))
            ORDER BY i.captured_at DESC, i.id DESC
            LIMIT @row_limit
            """,
            new NpgsqlParameter<int>("markdown_chars", MarkdownPrefixChars),
            new NpgsqlParameter<string?>("tier", NpgsqlDbType.Text) { TypedValue = filter.Tier?.ToString() },
            new NpgsqlParameter<string?>("kind", NpgsqlDbType.Text) { TypedValue = filter.Kind?.ToString() },
            new NpgsqlParameter<bool>("favorites_only", filter.IsFavoritesOnly),
            new NpgsqlParameter<Guid?>("collection_id", NpgsqlDbType.Uuid) { TypedValue = scope.CollectionId },
            new NpgsqlParameter<Guid?>("tag_id", NpgsqlDbType.Uuid) { TypedValue = scope.TagId },
            new NpgsqlParameter<DateTimeOffset?>("after_captured_at", NpgsqlDbType.TimestampTz) { TypedValue = after?.CapturedAt },
            new NpgsqlParameter<Guid?>("after_id", NpgsqlDbType.Uuid) { TypedValue = after?.Id },
            new NpgsqlParameter<int>("row_limit", limit + 1)).ToArrayAsync(cancellationToken);

        var page = rows.Take(limit).Select(ToItem).ToArray();
        var nextCursor = rows.Length > limit ? new LibraryCursor(page[^1].CapturedAt, page[^1].Id).Encode() : null;
        return new LibraryPage(page, nextCursor);
    }

    /// <summary>
    /// Reads one capture with the listed fields plus its full reader text, which archived outputs it has, its tags and the
    /// collections it belongs to, or <see langword="null" /> if it does not exist.
    /// </summary>
    public async Task<LibraryItemDetail?> FindAsync(Guid id, CancellationToken cancellationToken)
    {
        var rows = await db.Database.SqlQueryRaw<LibraryDetailRow>(ItemColumnsSql + """
            ,
                i.readable_markdown AS "ReadableMarkdown", i.notes AS "Notes",
                i.html_snapshot_blob IS NOT NULL AS "HasHtmlSnapshot",
                i.visual_snapshot_blob IS NOT NULL AS "HasVisualSnapshot"
            """ + ItemSourceSql + """
            WHERE i.id = @id
            """,
            new NpgsqlParameter<int>("markdown_chars", MarkdownPrefixChars),
            new NpgsqlParameter<Guid>("id", id)).ToArrayAsync(cancellationToken);
        if (rows.Length == 0)
        {
            return null;
        }
        var row = rows[0];
        var item = ToItem(new LibraryRow(row.Id, row.Kind, row.Tier, row.Title, row.CanonicalUrl, row.Domain, row.CapturedAt, row.ExpiresAt,
            row.IsFavorite, row.MarkdownPrefix, row.AssetId, row.Width, row.Height, row.HasThumbnail));
        var tags = await CurationService.ReadTagsAsync(db, id, cancellationToken);
        var collections = await (from membership in db.CollectionItems
                                 where membership.ItemId == id
                                 join collection in db.Collections on membership.CollectionId equals collection.Id
                                 orderby collection.Name, collection.Id
                                 select new ItemCollection(collection.Id, collection.Name)).ToArrayAsync(cancellationToken);
        return new LibraryItemDetail(item.Id, item.Kind, item.Tier, item.Title, item.CanonicalUrl, item.Domain, item.CapturedAt, item.ExpiresAt,
            item.IsFavorite, item.Excerpt, item.Preview, row.ReadableMarkdown, row.Notes, row.HasHtmlSnapshot, row.HasVisualSnapshot, tags, collections);
    }

    /// <summary>Lists one page of collections by name, breaking ties by ID so equal names can span pages.</summary>
    public Task<LibraryFacet[]> ListCollectionsAsync(int offset, CancellationToken cancellationToken) => db.Database.SqlQuery<LibraryFacet>($"""
        SELECT c.id AS "Id", c.name AS "Name", count(m.item_id)::int AS "ItemCount"
        FROM collections c LEFT JOIN collection_items m ON m.collection_id = c.id
        GROUP BY c.id, c.name
        ORDER BY c.name, c.id
        LIMIT {MaxListedCollections} OFFSET {offset}
        """).ToArrayAsync(cancellationToken);

    /// <summary>Counts items per collection, including empty collections, and items per tag in use regardless of provenance.</summary>
    public async Task<LibraryFacets> ReadFacetsAsync(CancellationToken cancellationToken)
    {
        var collections = await ListCollectionsAsync(0, cancellationToken);
        var tags = await db.Database.SqlQuery<LibraryFacet>($"""
            SELECT t.id AS "Id", t.name AS "Name", count(DISTINCT it.item_id)::int AS "ItemCount"
            FROM tags t JOIN item_tags it ON it.tag_id = t.id
            GROUP BY t.id, t.name
            ORDER BY count(DISTINCT it.item_id) DESC, t.name, t.id
            LIMIT {MaxTagFacets}
            """).ToArrayAsync(cancellationToken);
        return new LibraryFacets(collections, tags);
    }

    /// <summary>
    /// Selects the listed fields of items aliased <c>i</c> and their primary asset. Callers append the <c>WHERE</c> clause and
    /// supply <c>@markdown_chars</c>.
    /// </summary>
    private const string ItemProjectionSql = ItemColumnsSql + ItemSourceSql;

    /// <summary>The listed columns. The single-item read appends more columns before <see cref="ItemSourceSql" />.</summary>
    private const string ItemColumnsSql = """
        SELECT i.id AS "Id", i.kind AS "Kind", i.tier AS "Tier", i.title AS "Title",
            i.canonical_url AS "CanonicalUrl", i.domain AS "Domain", i.captured_at AS "CapturedAt",
            i.expires_at AS "ExpiresAt", i.is_favorite AS "IsFavorite",
            left(i.readable_markdown, @markdown_chars) AS "MarkdownPrefix",
            a.id AS "AssetId", a.width AS "Width", a.height AS "Height", a.thumbnail_blob IS NOT NULL AS "HasThumbnail"
        """;

    /// <summary>Joins each item to its primary asset and ends with a line break so callers can append the <c>WHERE</c> clause.</summary>
    private const string ItemSourceSql = """

        FROM items i
        LEFT JOIN assets a ON a.id = i.primary_asset_id

        """;

    /// <summary>Shapes a row's excerpt and preview for the API.</summary>
    private static LibraryItem ToItem(LibraryRow row) => new(row.Id, row.Kind, row.Tier, row.Title, row.CanonicalUrl, row.Domain,
        row.CapturedAt, row.ExpiresAt, row.IsFavorite, ToExcerpt(row.MarkdownPrefix),
        row.AssetId is { } assetId ? new SearchPreview(assetId, row.Width!.Value, row.Height!.Value, row.HasThumbnail) : null);

    /// <summary>
    /// Turns the start of the readable Markdown into one line of plain text: images are dropped, links keep their text,
    /// and block and emphasis markers are removed. The result is cut at a word boundary when it is too long.
    /// </summary>
    internal static string? ToExcerpt(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown))
        {
            return null;
        }
        var text = MarkdownImage().Replace(markdown, " ");
        text = MarkdownLink().Replace(text, "$1");
        text = MarkdownBlockMarker().Replace(text, "");
        text = MarkdownEmphasis().Replace(text, "");
        text = Whitespace().Replace(text, " ").Trim();
        if (text.Length == 0)
        {
            return null;
        }
        if (text.Length <= MaxExcerptChars)
        {
            return text;
        }
        var cut = text[..(MaxExcerptChars - 1)];
        var lastSpace = cut.LastIndexOf(' ');
        return (lastSpace > MaxExcerptChars / 2 ? cut[..lastSpace] : cut).TrimEnd() + "…";
    }

    [GeneratedRegex(@"!\[[^\]\n]*\]\([^)\n]*\)", RegexOptions.None, matchTimeoutMilliseconds: 100)]
    private static partial Regex MarkdownImage();

    [GeneratedRegex(@"\[([^\]\n]*)\]\([^)\n]*\)", RegexOptions.None, matchTimeoutMilliseconds: 100)]
    private static partial Regex MarkdownLink();

    [GeneratedRegex(@"^[ \t]*(?:[#>]+|[-*+]|\d+\.)[ \t]+", RegexOptions.Multiline, matchTimeoutMilliseconds: 100)]
    private static partial Regex MarkdownBlockMarker();

    [GeneratedRegex(@"[*_`~]+", RegexOptions.None, matchTimeoutMilliseconds: 100)]
    private static partial Regex MarkdownEmphasis();

    [GeneratedRegex(@"\s+", RegexOptions.None, matchTimeoutMilliseconds: 100)]
    private static partial Regex Whitespace();

    /// <summary>One listed item before its excerpt and preview are shaped for the API.</summary>
    private sealed record LibraryRow(Guid Id, string Kind, string Tier, string? Title, string? CanonicalUrl, string? Domain,
        DateTimeOffset CapturedAt, DateTimeOffset? ExpiresAt, bool IsFavorite, string? MarkdownPrefix,
        Guid? AssetId, int? Width, int? Height, bool HasThumbnail);

    /// <summary>A <see cref="LibraryRow" /> with the extra columns of the single-item read.</summary>
    private sealed record LibraryDetailRow(Guid Id, string Kind, string Tier, string? Title, string? CanonicalUrl, string? Domain,
        DateTimeOffset CapturedAt, DateTimeOffset? ExpiresAt, bool IsFavorite, string? MarkdownPrefix,
        Guid? AssetId, int? Width, int? Height, bool HasThumbnail, string? ReadableMarkdown, string? Notes, bool HasHtmlSnapshot, bool HasVisualSnapshot);
}

/// <summary>Limits a listing to one collection or one tag. Both are <see langword="null" /> for the whole library.</summary>
public sealed record LibraryScope(Guid? CollectionId, Guid? TagId);

/// <summary>
/// The position after the last item of a page. Its text form is opaque to clients: base64url of the capture time in
/// UTC ticks and the item ID.
/// </summary>
public sealed record LibraryCursor(DateTimeOffset CapturedAt, Guid Id)
{
    /// <summary>Longest text form a caller may send back.</summary>
    public const int MaxEncodedLength = 96;

    /// <summary>Produces the text form returned to clients.</summary>
    public string Encode() => Base64Url.EncodeToString(Encoding.ASCII.GetBytes(
        $"{CapturedAt.UtcTicks.ToString(CultureInfo.InvariantCulture)}.{Id:N}"));

    /// <summary>Accepts only a value produced by <see cref="Encode" />.</summary>
    public static bool TryParse(string? value, out LibraryCursor? cursor)
    {
        cursor = null;
        if (value is not { Length: > 0 and <= MaxEncodedLength } || !Base64Url.IsValid(value))
        {
            return false;
        }
        var parts = Encoding.ASCII.GetString(Base64Url.DecodeFromChars(value)).Split('.');
        if (parts.Length != 2 || !long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks) ||
            ticks < DateTimeOffset.MinValue.UtcTicks || ticks > DateTimeOffset.MaxValue.UtcTicks ||
            !Guid.TryParseExact(parts[1], "N", out var id))
        {
            return false;
        }
        cursor = new LibraryCursor(new DateTimeOffset(ticks, TimeSpan.Zero), id);
        return true;
    }
}

/// <summary>One page of items and the cursor for the next page, or <see langword="null" /> at the end.</summary>
public sealed record LibraryPage(LibraryItem[] Items, string? NextCursor);

/// <summary>A listed capture with its retention state, a plain-text excerpt and its primary image preview.</summary>
public sealed record LibraryItem(Guid Id, string Kind, string Tier, string? Title, string? CanonicalUrl, string? Domain,
    DateTimeOffset CapturedAt, DateTimeOffset? ExpiresAt, bool IsFavorite, string? Excerpt, SearchPreview? Preview);

/// <summary>
/// One capture as the item view reads it: the listed fields, the owner's notes, the full readable Markdown, whether a single-file HTML snapshot
/// and a visual screenshot are stored, each tag assignment with its provenance, and the collections it belongs to by name.
/// </summary>
public sealed record LibraryItemDetail(Guid Id, string Kind, string Tier, string? Title, string? CanonicalUrl, string? Domain,
    DateTimeOffset CapturedAt, DateTimeOffset? ExpiresAt, bool IsFavorite, string? Excerpt, SearchPreview? Preview,
    string? ReadableMarkdown, string? Notes, bool HasHtmlSnapshot, bool HasVisualSnapshot, CuratedTag[] Tags, ItemCollection[] Collections);

/// <summary>A collection an item belongs to.</summary>
public sealed record ItemCollection(Guid Id, string Name);

/// <summary>The owner's collections and most used tags with their item counts.</summary>
public sealed record LibraryFacets(LibraryFacet[] Collections, LibraryFacet[] Tags);

/// <summary>A collection or tag and the number of items it contains.</summary>
public sealed record LibraryFacet(Guid Id, string Name, int ItemCount);
