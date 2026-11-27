using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Violet.Infrastructure.Library;
using Violet.Infrastructure.Persistence.Entities;
using Xunit;
using static Violet.Tests.OwnerAuthTestHost;
using static Violet.Tests.WorkspaceReadEndpointsTests;

namespace Violet.Tests;

/// <summary>Exercises the owner library listing and its collection and tag summary against PostgreSQL.</summary>
public sealed class LibraryEndpointsTests
{
    private const string ItemsPath = "/api/library/items";
    private const string FacetsPath = "/api/library/facets";
    private static readonly DateTimeOffset Start = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    /// <summary>Tier, media, favorite, collection and tag filters combine, and pages follow capture order without gaps.</summary>
    [Fact]
    public async Task ListingFiltersAndPagesNewestFirstWithoutGapsOrDuplicates()
    {
        await using var database = await OwnerBootstrapTestDatabase.CreateAsync();
        await using var app = Create(database);
        using var client = CreateReadClient(app);
        var session = await SignInAsync(app);
        var library = await SeedLibraryAsync(database);
        var token = TestCancellation;

        var all = await ListAsync(client, session, "", token);
        Assert.Equal(library.NewestFirst, all.Ids);
        Assert.Null(all.NextCursor);

        Assert.Equal(library.NewestFirst.Where(library.Vault.Contains), (await ListAsync(client, session, "?tier=Vault", token)).Ids);
        Assert.Equal(library.NewestFirst.Where(id => !library.Vault.Contains(id)),
            (await ListAsync(client, session, "?tier=Stream", token)).Ids);
        Assert.Equal(library.NewestFirst.Where(library.Favorites.Contains),
            (await ListAsync(client, session, "?tier=Favorites", token)).Ids);
        Assert.Equal(library.NewestFirst.Where(library.Images.Contains),
            (await ListAsync(client, session, "?media=Images", token)).Ids);
        Assert.Equal(library.NewestFirst.Where(id => library.Vault.Contains(id) && !library.Images.Contains(id)),
            (await ListAsync(client, session, "?tier=Vault&media=Webpages", token)).Ids);
        Assert.Equal(library.NewestFirst.Where(library.CollectionMembers.Contains),
            (await ListAsync(client, session, $"?collection={library.CollectionId}", token)).Ids);
        Assert.Equal(library.NewestFirst.Where(id => library.TagMembers.Contains(id) && library.Images.Contains(id)),
            (await ListAsync(client, session, $"?tag={library.TagId}&media=Images", token)).Ids);
        Assert.Empty((await ListAsync(client, session, $"?collection={Guid.NewGuid()}", token)).Ids);

        // Two items share a capture time, so the ID tiebreak decides the order across a page boundary.
        var paged = new List<Guid>();
        string? cursor = null;
        do
        {
            var page = await ListAsync(client, session, cursor is null ? "?limit=2" : $"?limit=2&cursor={cursor}", token);
            Assert.InRange(page.Ids.Length, 1, 2);
            paged.AddRange(page.Ids);
            cursor = page.NextCursor;
        } while (cursor is not null);
        Assert.Equal(library.NewestFirst, paged);

        var first = await ListAsync(client, session, "?tier=Stream&limit=1", token);
        var image = Assert.Single(first.Items);
        Assert.Equal("Image", image.GetProperty("kind").GetString());
        Assert.Equal("Stream", image.GetProperty("tier").GetString());
        Assert.True(image.GetProperty("isFavorite").GetBoolean());
        Assert.Equal(JsonValueKind.Null, image.GetProperty("excerpt").ValueKind);
        var preview = image.GetProperty("preview");
        Assert.Equal(640, preview.GetProperty("width").GetInt32());
        Assert.Equal(480, preview.GetProperty("height").GetInt32());
        Assert.False(preview.GetProperty("hasThumbnail").GetBoolean());
        Assert.NotEqual(JsonValueKind.Null, image.GetProperty("expiresAt").ValueKind);

        var article = (await ListAsync(client, session, "?tier=Vault&media=Webpages&limit=1", token)).Items.Single();
        Assert.Equal("Field notes", article.GetProperty("title").GetString());
        Assert.Equal("https://notes.test/field", article.GetProperty("canonicalUrl").GetString());
        Assert.Equal("Field notes Moss grows on the north side. See the river for details.", article.GetProperty("excerpt").GetString());
        Assert.Equal(JsonValueKind.Null, article.GetProperty("preview").ValueKind);
        Assert.Equal(JsonValueKind.Null, article.GetProperty("expiresAt").ValueKind);
    }

    /// <summary>A single item read returns every listed field unchanged, and an unknown ID is not found.</summary>
    [Fact]
    public async Task ItemReadMatchesTheListedItemOrIsNotFound()
    {
        await using var database = await OwnerBootstrapTestDatabase.CreateAsync();
        await using var app = Create(database);
        using var client = CreateReadClient(app);
        var session = await SignInAsync(app);
        var library = await SeedLibraryAsync(database);
        var token = TestCancellation;

        var listed = (await ListAsync(client, session, "", token)).Items;
        foreach (var expected in listed)
        {
            using var response = await GetAsync(client, $"{ItemsPath}/{expected.GetProperty("id").GetGuid()}", session, token);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
            var item = await response.Content.ReadFromJsonAsync<JsonElement>(token);
            foreach (var field in expected.EnumerateObject())
            {
                Assert.Equal(field.Value.GetRawText(), item.GetProperty(field.Name).GetRawText());
            }
        }
        Assert.Equal(library.NewestFirst.Length, listed.Length);

        await AssertStatusAsync(HttpStatusCode.NotFound, GetAsync(client, $"{ItemsPath}/{Guid.NewGuid()}", session, token));
        await AssertStatusAsync(HttpStatusCode.NotFound, GetAsync(client, $"{ItemsPath}/not-a-uuid", session, token));
    }

    /// <summary>
    /// The item read adds the full reader text, which archived outputs exist, and each tag assignment with its provenance,
    /// listing a tag twice when both the owner and AI assigned it.
    /// </summary>
    [Fact]
    public async Task ItemReadAddsReaderTextArchivedOutputsAndTagProvenance()
    {
        await using var database = await OwnerBootstrapTestDatabase.CreateAsync();
        await using var app = Create(database);
        using var client = CreateReadClient(app);
        var session = await SignInAsync(app);
        var token = TestCancellation;
        var markdown = $"""
            # Field notes

            {new string('m', LibraryBrowser.MaxExcerptChars * 10)}

            <script>alert(1)</script>
            """;
        var archived = Seed(ItemKind.Webpage, StorageTier.Vault, Start, title: "Field notes", url: "https://notes.test/field", markdown: markdown);
        archived.HtmlSnapshotBlob = new string('b', 64);
        archived.VisualSnapshotBlob = new string('c', 64);
        var passing = Seed(ItemKind.Webpage, StorageTier.Stream, Start.AddMinutes(-1));
        var moss = new Tag { Id = Guid.NewGuid(), Name = "moss" };
        var lichen = new Tag { Id = Guid.NewGuid(), Name = "lichen" };
        await using (var db = database.CreateContext())
        {
            db.AddRange(archived, passing, moss, lichen);
            db.AddRange(new ItemTag { ItemId = archived.Id, TagId = moss.Id, Source = TagSource.Ai },
                new ItemTag { ItemId = archived.Id, TagId = moss.Id, Source = TagSource.Manual },
                new ItemTag { ItemId = archived.Id, TagId = lichen.Id, Source = TagSource.Ai });
            await db.SaveChangesAsync(token);
        }

        var detail = await ReadItemAsync(client, session, archived.Id, token);
        Assert.Equal(markdown, detail.GetProperty("readableMarkdown").GetString());
        Assert.True(detail.GetProperty("hasHtmlSnapshot").GetBoolean());
        Assert.True(detail.GetProperty("hasVisualSnapshot").GetBoolean());
        Assert.Equal([(lichen.Id, "lichen", "ai"), (moss.Id, "moss", "ai"), (moss.Id, "moss", "manual")],
            detail.GetProperty("tags").EnumerateArray()
                .Select(tag => (tag.GetProperty("id").GetGuid(), tag.GetProperty("name").GetString()!, tag.GetProperty("source").GetString()!)));
        Assert.True(detail.GetProperty("excerpt").GetString()!.Length <= LibraryBrowser.MaxExcerptChars);

        var bare = await ReadItemAsync(client, session, passing.Id, token);
        Assert.Equal(JsonValueKind.Null, bare.GetProperty("readableMarkdown").ValueKind);
        Assert.False(bare.GetProperty("hasHtmlSnapshot").GetBoolean());
        Assert.False(bare.GetProperty("hasVisualSnapshot").GetBoolean());
        Assert.Empty(bare.GetProperty("tags").EnumerateArray());
        Assert.Empty(bare.GetProperty("collections").EnumerateArray());

        // The listing keeps its shape: no reader text, archive flags, tags or collections.
        var listed = (await ListAsync(client, session, "", token)).Items.Single(item => item.GetProperty("id").GetGuid() == archived.Id);
        foreach (var name in new[] { "readableMarkdown", "hasHtmlSnapshot", "hasVisualSnapshot", "tags", "collections" })
        {
            Assert.False(listed.TryGetProperty(name, out _), $"The listing returned {name}.");
        }
    }

    /// <summary>Counts include empty collections and both tag provenances, without counting an item twice.</summary>
    [Fact]
    public async Task FacetsCountCollectionsAndTagsInUse()
    {
        await using var database = await OwnerBootstrapTestDatabase.CreateAsync();
        await using var app = Create(database);
        using var client = CreateReadClient(app);
        var session = await SignInAsync(app);
        var library = await SeedLibraryAsync(database);

        using var response = await GetAsync(client, FacetsPath, session, TestCancellation);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var facets = await response.Content.ReadFromJsonAsync<JsonElement>(TestCancellation);
        Assert.Equal(new[] { ("Empty shelf", 0), ("Reading list", library.CollectionMembers.Count) }, ReadFacets(facets.GetProperty("collections")));
        Assert.Equal(new[] { ("lichen", library.TagMembers.Count) }, ReadFacets(facets.GetProperty("tags")));
    }

    /// <summary>All library routes need the owner's live cookie on the configured HTTPS origin and reject device tokens.</summary>
    [Fact]
    public async Task LibraryReadsRequireTheOwnerSessionOnTheConfiguredOrigin()
    {
        await using var database = await OwnerBootstrapTestDatabase.CreateAsync();
        await using var app = Create(database);
        using var owner = new Browser(app);
        using var client = CreateReadClient(app);
        var (session, bearer) = await SignInAndPairAsync(owner);
        var token = TestCancellation;
        // An unknown item is a 404 for the owner, which shows the item route was reached past the session check.
        foreach (var (route, ownerStatus) in new[]
            { (ItemsPath, HttpStatusCode.OK), (FacetsPath, HttpStatusCode.OK), ($"{ItemsPath}/{Guid.NewGuid()}", HttpStatusCode.NotFound) })
        {
            await AssertStatusAsync(HttpStatusCode.Unauthorized, GetAsync(client, route, null, token));
            await AssertStatusAsync(HttpStatusCode.Unauthorized, GetAsync(client, route, null, token, bearer: bearer));
            await AssertStatusAsync(HttpStatusCode.Forbidden, GetAsync(client, route, session, token, origin: "https://other.test"));
            await AssertStatusAsync(HttpStatusCode.Forbidden, GetAsync(client, "http://violet.test" + route, session, token));
            await AssertStatusAsync(ownerStatus, GetAsync(client, route, session, token));
        }
        await AssertStatusAsync(HttpStatusCode.NoContent, owner.PostAsync("/logout"));
        await AssertStatusAsync(HttpStatusCode.Unauthorized, GetAsync(client, ItemsPath, session, token));
    }

    /// <summary>Each query value is validated before the database is read.</summary>
    [Fact]
    public async Task ListingRejectsMalformedQueries()
    {
        await using var database = await OwnerBootstrapTestDatabase.CreateAsync();
        await using var app = Create(database);
        using var client = CreateReadClient(app);
        var session = await SignInAsync(app);
        var validCursor = new LibraryCursor(Start, Guid.NewGuid()).Encode();
        string[] invalid =
        [
            "?tier=Archive", "?tier=Vault&tier=Stream", "?media=Pages", "?collection=shelf", $"?tag={Guid.NewGuid():N}",
            $"?collection={Guid.NewGuid()}&tag={Guid.NewGuid()}", "?cursor=not-a-cursor", $"?cursor={validCursor}&cursor={validCursor}",
            "?limit=0", $"?limit={LibraryBrowser.MaxPageSize + 1}", "?limit=-1", "?limit=ten", "?limit=1&limit=2",
        ];
        foreach (var query in invalid)
        {
            using var response = await GetAsync(client, ItemsPath + query, session, TestCancellation);
            Assert.True(response.StatusCode == HttpStatusCode.BadRequest, $"{query} returned {response.StatusCode}.");
        }
        Assert.Empty((await ListAsync(client, session, $"?cursor={validCursor}&limit={LibraryBrowser.MaxPageSize}", TestCancellation)).Ids);
    }

    /// <summary>Signs in through the real login route and returns the session cookie value.</summary>
    private static async Task<string> SignInAsync(WebApplicationFactory<Program> app)
    {
        using var owner = new Browser(app);
        await AssertStatusAsync(HttpStatusCode.NoContent, owner.PostAsync("/login", new { password = Password }));
        return Assert.IsType<string>(owner[SessionCookie]);
    }

    /// <summary>Reads one page and its item IDs in response order.</summary>
    private static async Task<(Guid[] Ids, JsonElement[] Items, string? NextCursor)> ListAsync(HttpClient client, string session, string query,
        CancellationToken cancellationToken)
    {
        using var response = await GetAsync(client, ItemsPath + query, session, cancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        var page = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
        var items = page.GetProperty("items").EnumerateArray().ToArray();
        return ([.. items.Select(item => item.GetProperty("id").GetGuid())], items, page.GetProperty("nextCursor").GetString());
    }

    /// <summary>Reads one item and checks that the response cannot be cached.</summary>
    private static async Task<JsonElement> ReadItemAsync(HttpClient client, string session, Guid id, CancellationToken cancellationToken)
    {
        using var response = await GetAsync(client, $"{ItemsPath}/{id}", session, cancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        return await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
    }

    /// <summary>Reads facet names and counts in response order.</summary>
    private static (string Name, int Count)[] ReadFacets(JsonElement facets) =>
        [.. facets.EnumerateArray().Select(facet => (facet.GetProperty("name").GetString()!, facet.GetProperty("itemCount").GetInt32()))];

    /// <summary>
    /// Stores six items with known tiers, kinds, favorites, memberships and capture times, two of which share a capture
    /// time. Returns the expected newest-first order and each subset.
    /// </summary>
    private static async Task<SeededLibrary> SeedLibraryAsync(OwnerBootstrapTestDatabase database)
    {
        await using var db = database.CreateContext();
        var asset = new Asset
        {
            Id = Guid.NewGuid(),
            Sha256 = new string('a', 64),
            MimeType = "image/png",
            Width = 640,
            Height = 480,
            ByteSize = 1024,
        };
        // PostgreSQL orders UUIDs by their bytes, which matches ordinal order of the hexadecimal text.
        var tiedIds = new[] { Guid.NewGuid(), Guid.NewGuid() }.OrderBy(id => id.ToString("N"), StringComparer.Ordinal).ToArray();
        var article = Seed(ItemKind.Webpage, StorageTier.Vault, Start.AddMinutes(-1), title: "Field notes",
            url: "https://notes.test/field",
            markdown: "# Field notes\n\n**Moss** grows on the _north_ side. ![leaf](https://notes.test/leaf.png) See [the river](https://notes.test/river) for details.");
        var items = new[]
        {
            Seed(ItemKind.Image, StorageTier.Stream, Start, isFavorite: true, primaryAssetId: asset.Id),
            article,
            Seed(ItemKind.Webpage, StorageTier.Stream, Start.AddMinutes(-2), id: tiedIds[1]),
            Seed(ItemKind.Image, StorageTier.Vault, Start.AddMinutes(-2), id: tiedIds[0], isFavorite: true, primaryAssetId: asset.Id),
            Seed(ItemKind.Webpage, StorageTier.Vault, Start.AddMinutes(-3)),
            Seed(ItemKind.Image, StorageTier.Stream, Start.AddMinutes(-4), primaryAssetId: asset.Id),
        };
        var reading = new Collection { Id = Guid.NewGuid(), Name = "Reading list", CreatedAt = Start };
        var empty = new Collection { Id = Guid.NewGuid(), Name = "Empty shelf", CreatedAt = Start };
        var lichen = new Tag { Id = Guid.NewGuid(), Name = "lichen" };
        HashSet<Guid> collectionMembers = [items[1].Id, items[3].Id, items[4].Id];
        HashSet<Guid> tagMembers = [items[0].Id, items[1].Id, items[5].Id];
        db.Add(asset);
        db.AddRange(items);
        db.AddRange(reading, empty, lichen);
        db.AddRange(collectionMembers.Select(id => new CollectionItem { CollectionId = reading.Id, ItemId = id }));
        db.AddRange(tagMembers.Select(id => new ItemTag { ItemId = id, TagId = lichen.Id, Source = TagSource.Manual }));
        // The same tag from AI provenance must not count the item twice.
        db.Add(new ItemTag { ItemId = items[0].Id, TagId = lichen.Id, Source = TagSource.Ai });
        await db.SaveChangesAsync(TestCancellation);
        return new SeededLibrary([.. items.Select(item => item.Id)],
            [.. items.Where(item => item.Tier == StorageTier.Vault).Select(item => item.Id)],
            [.. items.Where(item => item.IsFavorite).Select(item => item.Id)],
            [.. items.Where(item => item.Kind == ItemKind.Image).Select(item => item.Id)],
            reading.Id, collectionMembers, lichen.Id, tagMembers);
    }

    /// <summary>Builds an item that satisfies the tier expiry rule.</summary>
    private static Item Seed(ItemKind kind, StorageTier tier, DateTimeOffset capturedAt, Guid? id = null, bool isFavorite = false,
        Guid? primaryAssetId = null, string? title = null, string? url = null, string? markdown = null) => new()
        {
            Id = id ?? Guid.NewGuid(),
            Kind = kind,
            Tier = tier,
            CapturedAt = capturedAt,
            ExpiresAt = tier == StorageTier.Stream ? capturedAt.AddDays(30) : null,
            IsFavorite = isFavorite,
            PrimaryAssetId = primaryAssetId,
            Title = title,
            Url = url,
            CanonicalUrl = url,
            ReadableMarkdown = markdown,
        };

    /// <summary>Expected order and subsets of the seeded items.</summary>
    private sealed record SeededLibrary(Guid[] NewestFirst, HashSet<Guid> Vault, HashSet<Guid> Favorites, HashSet<Guid> Images,
        Guid CollectionId, HashSet<Guid> CollectionMembers, Guid TagId, HashSet<Guid> TagMembers);
}
