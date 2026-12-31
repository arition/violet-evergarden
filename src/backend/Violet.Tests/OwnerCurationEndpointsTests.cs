using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Violet.Infrastructure.Persistence.Entities;
using Xunit;
using static Violet.Tests.OwnerAuthTestHost;
using static Violet.Tests.WorkspaceReadEndpointsTests;

namespace Violet.Tests;

/// <summary>Exercises the owner's promotion, tag, and collection routes under the workspace session and Origin policy against PostgreSQL.</summary>
public sealed class OwnerCurationEndpointsTests
{
    private const string ItemsPath = "/api/library/items";
    private const string CollectionsPath = "/api/library/collections";
    private static readonly DateTimeOffset Start = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    /// <summary>
    /// Promotion preserves the favorite and notes and clears expiry. Manual and AI assignments of the same tag stay separate until the AI one is
    /// accepted, and removal touches only the named provenance.
    /// </summary>
    [Fact]
    public async Task PromotesAStreamItemAndKeepsTagProvenanceDistinct()
    {
        await using var database = await OwnerBootstrapTestDatabase.CreateAsync();
        await using var app = Create(database);
        using var client = CreateReadClient(app);
        using var owner = new Browser(app);
        await AssertStatusAsync(HttpStatusCode.NoContent, owner.PostAsync("/login", new { password = Password }));
        var session = owner[SessionCookie]!;
        var (itemId, harbor) = await SeedStreamItemAsync(database);
        var path = $"{ItemsPath}/{itemId}";

        // The notes editor must also accept saves longer than the ordinary 8 KiB curation limit.
        var notes = new string('深', 10_000);
        await AssertStatusAsync(HttpStatusCode.NoContent,
            SendAsync(client, HttpMethod.Put, $"{path}/favorite", session, content: Json(new { isFavorite = true })));
        await AssertStatusAsync(HttpStatusCode.NoContent,
            SendAsync(client, HttpMethod.Put, $"{path}/notes", session, content: Json(new { notes })));
        await AssertStatusAsync(HttpStatusCode.NoContent, SendAsync(client, HttpMethod.Put, $"{path}/promote", session));
        await AssertStatusAsync(HttpStatusCode.NoContent, SendAsync(client, HttpMethod.Put, $"{path}/promote", session));
        var promoted = await ReadItemAsync(client, session, itemId);
        Assert.Equal(itemId, promoted.GetProperty("id").GetGuid());
        Assert.Equal("Vault", promoted.GetProperty("tier").GetString());
        Assert.Equal(JsonValueKind.Null, promoted.GetProperty("expiresAt").ValueKind);
        Assert.True(promoted.GetProperty("isFavorite").GetBoolean());
        Assert.Equal(notes, promoted.GetProperty("notes").GetString());
        await AssertStatusAsync(HttpStatusCode.NoContent,
            SendAsync(client, HttpMethod.Put, $"{path}/notes", session, content: Json(new { notes = "" })));
        Assert.Equal(JsonValueKind.Null, (await ReadItemAsync(client, session, itemId)).GetProperty("notes").ValueKind);
        await using (var db = database.CreateContext())
        {
            var job = await db.EnrichmentJobs.AsNoTracking().SingleAsync(job => job.ItemId == itemId, TestCancellation);
            Assert.Equal((EnrichmentPass.Deep, EnrichmentJobState.Pending), (job.Pass, job.State));
        }

        await AssertStatusAsync(HttpStatusCode.NoContent,
            SendAsync(client, HttpMethod.Post, $"{path}/tags/manual", session, content: JsonContent.Create(new { name = "  harbor " })));
        Assert.Equal([("harbor", "ai"), ("harbor", "manual")], ReadTags(await ReadItemAsync(client, session, itemId)));
        await AssertStatusAsync(HttpStatusCode.NoContent, SendAsync(client, HttpMethod.Delete, $"{path}/tags/manual/{harbor}", session));
        Assert.Equal([("harbor", "ai")], ReadTags(await ReadItemAsync(client, session, itemId)));
        await AssertStatusAsync(HttpStatusCode.NoContent, SendAsync(client, HttpMethod.Put, $"{path}/tags/ai/{harbor}/accept", session));
        Assert.Equal([("harbor", "manual")], ReadTags(await ReadItemAsync(client, session, itemId)));
        // Accepting again keeps the manual assignment, and removing the absent AI assignment leaves it in place.
        await AssertStatusAsync(HttpStatusCode.NoContent, SendAsync(client, HttpMethod.Put, $"{path}/tags/ai/{harbor}/accept", session));
        await AssertStatusAsync(HttpStatusCode.NoContent, SendAsync(client, HttpMethod.Delete, $"{path}/tags/ai/{harbor}", session));
        Assert.Equal([("harbor", "manual")], ReadTags(await ReadItemAsync(client, session, itemId)));

        await AssertStatusAsync(HttpStatusCode.NotFound, SendAsync(client, HttpMethod.Put, $"{path}/tags/ai/{Guid.NewGuid()}/accept", session));
        await AssertStatusAsync(HttpStatusCode.NotFound, SendAsync(client, HttpMethod.Put, $"{ItemsPath}/{Guid.NewGuid()}/promote", session));
        await AssertStatusAsync(HttpStatusCode.NotFound, SendAsync(client, HttpMethod.Post, $"{ItemsPath}/{Guid.NewGuid()}/tags/manual", session,
            content: JsonContent.Create(new { name = "pier" })));
        await AssertStatusAsync(HttpStatusCode.BadRequest, SendAsync(client, HttpMethod.Delete, $"{path}/tags/owner/{harbor}", session));
        foreach (var name in new[] { " \t ", new string('n', 257), "pier\0" })
        {
            await AssertStatusAsync(HttpStatusCode.BadRequest,
                SendAsync(client, HttpMethod.Post, $"{path}/tags/manual", session, content: JsonContent.Create(new { name })));
        }
        await AssertStatusAsync(HttpStatusCode.BadRequest,
            SendAsync(client, HttpMethod.Post, $"{path}/tags/manual", session, content: new StringContent("{", Encoding.UTF8, "application/json")));
        await AssertStatusAsync(HttpStatusCode.UnsupportedMediaType,
            SendAsync(client, HttpMethod.Post, $"{path}/tags/manual", session, content: new StringContent("""{"name":"pier"}""", Encoding.UTF8, "text/plain")));
        await AssertStatusAsync(HttpStatusCode.RequestEntityTooLarge, SendAsync(client, HttpMethod.Post, $"{path}/tags/manual", session,
            content: JsonContent.Create(new { name = new string('n', 9 * 1024) })));
        Assert.Equal([("harbor", "manual")], ReadTags(await ReadItemAsync(client, session, itemId)));
    }

    /// <summary>
    /// One captured image joins two collections and is listed in each while the item, asset, and blob file counts stay the same.
    /// A change naming a missing collection or item changes nothing. Renaming and removal affect only the targeted collection, and
    /// deleting a collection drops its memberships while keeping the item.
    /// </summary>
    [Fact]
    public async Task AssignsAnItemToSeveralCollectionsWithoutCopyingItsMedia()
    {
        await using var database = await OwnerBootstrapTestDatabase.CreateAsync();
        using var blobs = new TestBlobDirectory();
        await using var app = Create(database, blobRoot: blobs.Path);
        using var client = CreateReadClient(app);
        using var owner = new Browser(app);
        var (session, bearer) = await SignInAndPairAsync(owner);
        var itemId = await CaptureImageAsync(client, bearer, "https://harbor.test/buoy.png", "Stream", CreatePng(), TestCancellation);
        var path = $"{ItemsPath}/{itemId}/collections";
        var storedFiles = ListBlobFiles(blobs);
        var storedRows = await CountMediaRowsAsync(database);

        var boards = await CreateCollectionAsync(client, session, " Boards ");
        var shelf = await CreateCollectionAsync(client, session, "Shelf");
        Assert.Equal(("Boards", 0), (boards.GetProperty("name").GetString(), boards.GetProperty("itemCount").GetInt32()));
        var boardsId = boards.GetProperty("id").GetGuid();
        var shelfId = shelf.GetProperty("id").GetGuid();
        for (var attempt = 0; attempt < 2; attempt++)
        {
            await AssertStatusAsync(HttpStatusCode.NoContent,
                SendAsync(client, HttpMethod.Post, path, session, content: Json(new { addTo = new[] { boardsId, shelfId, boardsId } })));
        }
        Assert.Equal(["Boards", "Shelf"], ReadCollectionNames(await ReadItemAsync(client, session, itemId)));
        foreach (var collectionId in new[] { boardsId, shelfId })
        {
            Assert.Equal([itemId], await ListIdsAsync(client, session, $"{ItemsPath}?collection={collectionId}"));
        }
        Assert.Equal([("Boards", 1), ("Shelf", 1)], await ListCollectionsAsync(client, session));
        Assert.Equal([("Shelf", 1)], await ListCollectionsAsync(client, session, "?offset=1"));
        Assert.Equal(storedFiles, ListBlobFiles(blobs));
        Assert.Equal(storedRows, await CountMediaRowsAsync(database));

        await AssertStatusAsync(HttpStatusCode.NotFound, SendAsync(client, HttpMethod.Post, path, session,
            content: Json(new { addTo = new[] { Guid.NewGuid() }, removeFrom = new[] { shelfId } })));
        await AssertStatusAsync(HttpStatusCode.NotFound, SendAsync(client, HttpMethod.Post, $"{ItemsPath}/{Guid.NewGuid()}/collections", session,
            content: Json(new { addTo = new[] { boardsId } })));
        object[] invalidChanges =
        [
            new { },
            new { addTo = Array.Empty<Guid>(), removeFrom = Array.Empty<Guid>() },
            new { addTo = new[] { boardsId }, removeFrom = new[] { boardsId } },
            new { removeFrom = Enumerable.Range(0, 101).Select(_ => Guid.NewGuid()).ToArray() },
            new { addTo = new[] { "not-a-uuid" } },
        ];
        foreach (var change in invalidChanges)
        {
            await AssertStatusAsync(HttpStatusCode.BadRequest, SendAsync(client, HttpMethod.Post, path, session, content: Json(change)));
        }
        await AssertStatusAsync(HttpStatusCode.UnsupportedMediaType, SendAsync(client, HttpMethod.Post, path, session,
            content: new StringContent($$"""{"addTo":["{{boardsId}}"]}""", Encoding.UTF8, "text/plain")));
        Assert.Equal(["Boards", "Shelf"], ReadCollectionNames(await ReadItemAsync(client, session, itemId)));

        await AssertStatusAsync(HttpStatusCode.NoContent,
            SendAsync(client, HttpMethod.Put, $"{CollectionsPath}/{shelfId}", session, content: Json(new { name = "Reading shelf" })));
        await AssertStatusAsync(HttpStatusCode.BadRequest,
            SendAsync(client, HttpMethod.Put, $"{CollectionsPath}/{shelfId}", session, content: Json(new { name = " \t " })));
        await AssertStatusAsync(HttpStatusCode.NotFound,
            SendAsync(client, HttpMethod.Put, $"{CollectionsPath}/{Guid.NewGuid()}", session, content: Json(new { name = "Elsewhere" })));
        await AssertStatusAsync(HttpStatusCode.NoContent,
            SendAsync(client, HttpMethod.Post, path, session, content: Json(new { removeFrom = new[] { boardsId } })));
        Assert.Equal(["Reading shelf"], ReadCollectionNames(await ReadItemAsync(client, session, itemId)));
        Assert.Empty(await ListIdsAsync(client, session, $"{ItemsPath}?collection={boardsId}"));

        await AssertStatusAsync(HttpStatusCode.NoContent, SendAsync(client, HttpMethod.Delete, $"{CollectionsPath}/{shelfId}", session));
        await AssertStatusAsync(HttpStatusCode.NotFound, SendAsync(client, HttpMethod.Delete, $"{CollectionsPath}/{shelfId}", session));
        Assert.Empty(ReadCollectionNames(await ReadItemAsync(client, session, itemId)));
        Assert.Equal([("Boards", 0)], await ListCollectionsAsync(client, session));
        Assert.Equal(storedFiles, ListBlobFiles(blobs));
        Assert.Equal(storedRows, await CountMediaRowsAsync(database));
    }

    /// <summary>Every write needs the live owner cookie and the exact configured Origin over HTTPS, and a device token is refused.</summary>
    [Fact]
    public async Task WritesRequireTheOwnerSessionAndTheExactOrigin()
    {
        await using var database = await OwnerBootstrapTestDatabase.CreateAsync();
        await using var app = Create(database);
        using var client = CreateReadClient(app);
        using var owner = new Browser(app);
        var (session, bearer) = await SignInAndPairAsync(owner);
        var (itemId, harbor) = await SeedStreamItemAsync(database);
        var path = $"{ItemsPath}/{itemId}";
        var collectionId = (await CreateCollectionAsync(client, session, "Boards")).GetProperty("id").GetGuid();
        (HttpMethod Method, string Route, object? Body)[] writes =
        [
            (HttpMethod.Put, $"{path}/promote", null),
            (HttpMethod.Put, $"{path}/favorite", new { isFavorite = true }),
            (HttpMethod.Put, $"{path}/notes", new { notes = "At low tide" }),
            (HttpMethod.Post, $"{path}/tags/manual", new { name = "pier" }),
            (HttpMethod.Put, $"{path}/tags/ai/{harbor}/accept", null),
            (HttpMethod.Delete, $"{path}/tags/ai/{harbor}", null),
            (HttpMethod.Post, $"{path}/collections", new { addTo = new[] { collectionId } }),
            (HttpMethod.Post, CollectionsPath, new { name = "Shelf" }),
            (HttpMethod.Put, $"{CollectionsPath}/{collectionId}", new { name = "Shelf" }),
            (HttpMethod.Delete, $"{CollectionsPath}/{collectionId}", null),
        ];
        foreach (var (method, route, body) in writes)
        {
            await AssertStatusAsync(HttpStatusCode.Unauthorized, SendAsync(client, method, route, null, content: Json(body)));
            await AssertStatusAsync(HttpStatusCode.Unauthorized, SendAsync(client, method, route, null, content: Json(body), bearer: bearer));
            await AssertStatusAsync(HttpStatusCode.Forbidden, SendAsync(client, method, route, session, origin: null, content: Json(body)));
            await AssertStatusAsync(HttpStatusCode.Forbidden, SendAsync(client, method, route, session, origin: "https://other.test", content: Json(body)));
            await AssertStatusAsync(HttpStatusCode.Forbidden, SendAsync(client, method, "http://violet.test" + route, session, content: Json(body)));
        }

        await AssertStatusAsync(HttpStatusCode.Unauthorized, GetAsync(client, CollectionsPath, null, TestCancellation));
        await AssertStatusAsync(HttpStatusCode.Unauthorized, GetAsync(client, CollectionsPath, null, TestCancellation, bearer: bearer));
        var unchanged = await ReadItemAsync(client, session, itemId);
        Assert.Equal("Stream", unchanged.GetProperty("tier").GetString());
        Assert.Equal([("harbor", "ai")], ReadTags(unchanged));
        Assert.Empty(ReadCollectionNames(unchanged));
        Assert.Equal([("Boards", 0)], await ListCollectionsAsync(client, session));

        await AssertStatusAsync(HttpStatusCode.NoContent, owner.PostAsync("/logout"));
        await AssertStatusAsync(HttpStatusCode.Unauthorized, SendAsync(client, HttpMethod.Put, $"{path}/promote", session));
    }

    /// <summary>Stores a Stream webpage with one AI tag and returns both IDs.</summary>
    private static async Task<(Guid ItemId, Guid TagId)> SeedStreamItemAsync(OwnerBootstrapTestDatabase database)
    {
        await using var db = database.CreateContext();
        var item = new Item
        {
            Id = Guid.NewGuid(),
            Kind = ItemKind.Webpage,
            Tier = StorageTier.Stream,
            Url = "https://harbor.test/tides",
            CanonicalUrl = "https://harbor.test/tides",
            Title = "Tide tables",
            CapturedAt = Start,
            ExpiresAt = Start.AddDays(30),
        };
        var tag = new Tag { Id = Guid.NewGuid(), Name = "harbor" };
        db.AddRange(item, tag, new ItemTag { ItemId = item.Id, TagId = tag.Id, Source = TagSource.Ai });
        await db.SaveChangesAsync(TestCancellation);
        return (item.Id, tag.Id);
    }

    /// <summary>Sends a request with the session cookie and, by default, the configured Origin header.</summary>
    internal static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, string path, string? session,
        string? origin = Origin, HttpContent? content = null, string? bearer = null)
    {
        using var request = new HttpRequestMessage(method, path) { Content = content };
        if (session is not null)
        {
            request.Headers.Add("Cookie", $"{SessionCookie}={session}");
        }
        if (origin is not null)
        {
            request.Headers.Add("Origin", origin);
        }
        if (bearer is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        }
        return await client.SendAsync(request, TestCancellation);
    }

    /// <summary>Serializes an optional request body.</summary>
    internal static JsonContent? Json(object? body) => body is null ? null : JsonContent.Create(body);

    /// <summary>Reads the item through the owner detail route.</summary>
    private static async Task<JsonElement> ReadItemAsync(HttpClient client, string session, Guid itemId)
    {
        using var response = await GetAsync(client, $"{ItemsPath}/{itemId}", session, TestCancellation);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>(TestCancellation);
    }

    /// <summary>Creates a collection through the owner route and returns its JSON summary.</summary>
    private static async Task<JsonElement> CreateCollectionAsync(HttpClient client, string session, string name)
    {
        using var response = await SendAsync(client, HttpMethod.Post, CollectionsPath, session, content: Json(new { name }));
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>(TestCancellation);
    }

    /// <summary>Reads the names and counts from one page in response order.</summary>
    private static async Task<(string?, int)[]> ListCollectionsAsync(HttpClient client, string session, string query = "")
    {
        using var response = await GetAsync(client, CollectionsPath + query, session, TestCancellation);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var collections = await response.Content.ReadFromJsonAsync<JsonElement>(TestCancellation);
        return [.. collections.EnumerateArray().Select(collection =>
            (collection.GetProperty("name").GetString(), collection.GetProperty("itemCount").GetInt32()))];
    }

    /// <summary>Reads the item IDs of one library page.</summary>
    private static async Task<Guid[]> ListIdsAsync(HttpClient client, string session, string route)
    {
        using var response = await GetAsync(client, route, session, TestCancellation);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var page = await response.Content.ReadFromJsonAsync<JsonElement>(TestCancellation);
        return [.. page.GetProperty("items").EnumerateArray().Select(item => item.GetProperty("id").GetGuid())];
    }

    /// <summary>Counts the rows that describe captured media, which collection changes must never add.</summary>
    private static async Task<(int Items, int Assets, int ItemAssets)> CountMediaRowsAsync(OwnerBootstrapTestDatabase database)
    {
        await using var db = database.CreateContext();
        return (await db.Items.CountAsync(TestCancellation), await db.Assets.CountAsync(TestCancellation),
            await db.ItemAssets.CountAsync(TestCancellation));
    }

    /// <summary>Lists the blob store's files by relative path.</summary>
    private static string[] ListBlobFiles(TestBlobDirectory blobs) =>
        [.. Directory.EnumerateFiles(blobs.Path, "*", SearchOption.AllDirectories).Select(file => Path.GetRelativePath(blobs.Path, file)).Order()];

    /// <summary>Lists the names of the collections the item belongs to, in response order.</summary>
    private static string?[] ReadCollectionNames(JsonElement item) =>
        [.. item.GetProperty("collections").EnumerateArray().Select(collection => collection.GetProperty("name").GetString())];

    /// <summary>Lists tag names and provenances in response order.</summary>
    private static (string?, string?)[] ReadTags(JsonElement item) =>
        [.. item.GetProperty("tags").EnumerateArray().Select(tag => (tag.GetProperty("name").GetString(), tag.GetProperty("source").GetString()))];
}
