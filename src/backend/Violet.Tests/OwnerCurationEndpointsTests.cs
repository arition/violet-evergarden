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

/// <summary>Exercises the owner's promotion and tag routes under the workspace session and Origin policy against PostgreSQL.</summary>
public sealed class OwnerCurationEndpointsTests
{
    private const string ItemsPath = "/api/library/items";
    private static readonly DateTimeOffset Start = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);

    /// <summary>
    /// Promotion keeps the item and clears its expiry. Manual and AI assignments of the same tag stay separate until the AI one is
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

        await AssertStatusAsync(HttpStatusCode.NoContent, SendAsync(client, HttpMethod.Put, $"{path}/promote", session));
        await AssertStatusAsync(HttpStatusCode.NoContent, SendAsync(client, HttpMethod.Put, $"{path}/promote", session));
        var promoted = await ReadItemAsync(client, session, itemId);
        Assert.Equal(itemId, promoted.GetProperty("id").GetGuid());
        Assert.Equal("Vault", promoted.GetProperty("tier").GetString());
        Assert.Equal(JsonValueKind.Null, promoted.GetProperty("expiresAt").ValueKind);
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
        (HttpMethod Method, string Route, object? Body)[] writes =
        [
            (HttpMethod.Put, $"{path}/promote", null),
            (HttpMethod.Post, $"{path}/tags/manual", new { name = "pier" }),
            (HttpMethod.Put, $"{path}/tags/ai/{harbor}/accept", null),
            (HttpMethod.Delete, $"{path}/tags/ai/{harbor}", null),
        ];
        foreach (var (method, route, body) in writes)
        {
            await AssertStatusAsync(HttpStatusCode.Unauthorized, SendAsync(client, method, route, null, content: Json(body)));
            await AssertStatusAsync(HttpStatusCode.Unauthorized, SendAsync(client, method, route, null, content: Json(body), bearer: bearer));
            await AssertStatusAsync(HttpStatusCode.Forbidden, SendAsync(client, method, route, session, origin: null, content: Json(body)));
            await AssertStatusAsync(HttpStatusCode.Forbidden, SendAsync(client, method, route, session, origin: "https://other.test", content: Json(body)));
            await AssertStatusAsync(HttpStatusCode.Forbidden, SendAsync(client, method, "http://violet.test" + route, session, content: Json(body)));
        }

        var unchanged = await ReadItemAsync(client, session, itemId);
        Assert.Equal("Stream", unchanged.GetProperty("tier").GetString());
        Assert.Equal([("harbor", "ai")], ReadTags(unchanged));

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

    /// <summary>Lists tag names and provenances in response order.</summary>
    private static (string?, string?)[] ReadTags(JsonElement item) =>
        [.. item.GetProperty("tags").EnumerateArray().Select(tag => (tag.GetProperty("name").GetString(), tag.GetProperty("source").GetString()))];
}
