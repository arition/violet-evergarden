using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Violet.Infrastructure.Persistence.Entities;
using Violet.Infrastructure.UrlCapture;
using Xunit;
using static Violet.Tests.OwnerAuthTestHost;
using static Violet.Tests.OwnerCurationEndpointsTests;
using static Violet.Tests.WorkspaceReadEndpointsTests;

namespace Violet.Tests;

/// <summary>Checks the owner's capture settings and direct Vault saves against disposable PostgreSQL schemas.</summary>
public sealed class OwnerSettingsEndpointsTests
{
    private const string SettingsPath = "/api/settings";
    private const string SaveImagePath = "/api/library/save/image";
    private const string SaveUrlPath = "/api/library/save/url";

    /// <summary>Saved settings survive a new API host, apply to later Stream captures only, and reach device preflight.</summary>
    [Fact]
    public async Task CaptureSettingsPersistAndApplyOnlyToLaterStreamCaptures()
    {
        await using var database = await OwnerBootstrapTestDatabase.CreateAsync();
        using var blobs = new TestBlobDirectory();
        var token = TestCancellation;
        await using var app = Create(database, blobRoot: blobs.Path);
        using var owner = new Browser(app);
        using var client = CreateReadClient(app);
        var (session, bearer) = await SignInAndPairAsync(owner);
        var before = await CaptureWebpageAsync(client, bearer, "https://settings.test/before", "Stream", token);
        Assert.Equal((30, false), await ReadSettingsAsync(client, session));

        using (var saved = await SendAsync(client, HttpMethod.Put, SettingsPath, session, content: Json(new { streamTtlDays = 7, visualSnapshotsEnabled = true })))
        {
            Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
            Assert.True(saved.Headers.CacheControl?.NoStore);
            Assert.Equal((7, true), ReadSettings(await saved.Content.ReadFromJsonAsync<JsonElement>(token)));
        }
        await using (var restarted = Create(database, blobRoot: blobs.Path))
        {
            using var restartedClient = CreateReadClient(restarted);
            Assert.Equal((7, true), await ReadSettingsAsync(restartedClient, session));
        }

        var after = await CaptureWebpageAsync(client, bearer, "https://settings.test/after", "Stream", token);
        await using var db = database.CreateContext();
        var items = await db.Items.AsNoTracking().ToDictionaryAsync(item => item.Id, token);
        Assert.InRange(items[after].ExpiresAt!.Value - items[after].CapturedAt, TimeSpan.FromDays(7) - TimeSpan.FromMinutes(1), TimeSpan.FromDays(7));
        Assert.InRange(items[before].ExpiresAt!.Value - items[before].CapturedAt, TimeSpan.FromDays(30) - TimeSpan.FromMinutes(1), TimeSpan.FromDays(30));
        using var preflight = new HttpRequestMessage(HttpMethod.Post, "/api/ingest/preflight") { Content = JsonContent.Create(new { }) };
        preflight.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        using var preflightResponse = await client.SendAsync(preflight, token);
        Assert.True((await preflightResponse.Content.ReadFromJsonAsync<JsonElement>(token)).GetProperty("visualSnapshotsEnabled").GetBoolean());
    }

    /// <summary>Only the live owner session with the exact Origin can change settings, and invalid values change nothing.</summary>
    [Fact]
    public async Task CaptureSettingsRejectInvalidValuesAndForeignCallers()
    {
        await using var database = await OwnerBootstrapTestDatabase.CreateAsync();
        await using var app = Create(database);
        using var owner = new Browser(app);
        using var client = CreateReadClient(app);
        var (session, bearer) = await SignInAndPairAsync(owner);
        object[] invalidBodies =
        [
            new { streamTtlDays = 0, visualSnapshotsEnabled = true },
            new { streamTtlDays = 3651, visualSnapshotsEnabled = true },
            new { streamTtlDays = 7 },
            new { streamTtlDays = 7.5, visualSnapshotsEnabled = false },
            new { streamTtlDays = 7, visualSnapshotsEnabled = "yes" },
        ];
        foreach (var body in invalidBodies)
        {
            await AssertStatusAsync(HttpStatusCode.BadRequest, SendAsync(client, HttpMethod.Put, SettingsPath, session, content: Json(body)));
        }
        var valid = new { streamTtlDays = 9, visualSnapshotsEnabled = true };
        await AssertStatusAsync(HttpStatusCode.Unauthorized, SendAsync(client, HttpMethod.Put, SettingsPath, null, content: Json(valid)));
        await AssertStatusAsync(HttpStatusCode.Unauthorized, SendAsync(client, HttpMethod.Put, SettingsPath, null, content: Json(valid), bearer: bearer));
        await AssertStatusAsync(HttpStatusCode.Forbidden, SendAsync(client, HttpMethod.Put, SettingsPath, session, origin: null, content: Json(valid)));
        await AssertStatusAsync(HttpStatusCode.Forbidden, SendAsync(client, HttpMethod.Put, SettingsPath, session, origin: "https://other.test", content: Json(valid)));
        await AssertStatusAsync(HttpStatusCode.Forbidden, SendAsync(client, HttpMethod.Put, "http://violet.test" + SettingsPath, session, content: Json(valid)));
        await AssertStatusAsync(HttpStatusCode.UnsupportedMediaType, SendAsync(client, HttpMethod.Put, SettingsPath, session,
            content: new StringContent("streamTtlDays=9", Encoding.UTF8, "application/x-www-form-urlencoded")));
        await AssertStatusAsync(HttpStatusCode.Unauthorized, SendAsync(client, HttpMethod.Get, SettingsPath, null, origin: null, bearer: bearer));
        Assert.Equal((30, false), await ReadSettingsAsync(client, session));

        await AssertStatusAsync(HttpStatusCode.NoContent, owner.PostAsync("/logout"));
        await AssertStatusAsync(HttpStatusCode.Unauthorized, SendAsync(client, HttpMethod.Put, SettingsPath, session, content: Json(valid)));
    }

    /// <summary>An uploaded image lands in Vault only when its bytes match its declared type and the owner's session sent it.</summary>
    [Fact]
    public async Task DirectImageSaveStoresMatchingRasterInVault()
    {
        await using var database = await OwnerBootstrapTestDatabase.CreateAsync();
        using var blobs = new TestBlobDirectory();
        var token = TestCancellation;
        await using var app = Create(database, blobRoot: blobs.Path);
        using var owner = new Browser(app);
        using var client = CreateReadClient(app);
        var (session, bearer) = await SignInAndPairAsync(owner);
        var png = await CreatePngAsync(token);

        await AssertStatusAsync(HttpStatusCode.BadRequest, SendAsync(client, HttpMethod.Post, SaveImagePath, session, content: Image(png, "image/jpeg")));
        await AssertStatusAsync(HttpStatusCode.UnsupportedMediaType, SendAsync(client, HttpMethod.Post, SaveImagePath, session,
            content: Image(Encoding.UTF8.GetBytes("<svg xmlns=\"http://www.w3.org/2000/svg\"/>"), "image/svg+xml")));
        var encoded = Image(png, "image/png");
        encoded.Headers.ContentEncoding.Add("gzip");
        await AssertStatusAsync(HttpStatusCode.UnsupportedMediaType, SendAsync(client, HttpMethod.Post, SaveImagePath, session, content: encoded));
        await AssertStatusAsync(HttpStatusCode.BadRequest, SendAsync(client, HttpMethod.Post, SaveImagePath, session, content: Image([], "image/png")));
        await AssertStatusAsync(HttpStatusCode.Unauthorized, SendAsync(client, HttpMethod.Post, SaveImagePath, null, content: Image(png, "image/png"), bearer: bearer));
        await AssertStatusAsync(HttpStatusCode.Forbidden, SendAsync(client, HttpMethod.Post, SaveImagePath, session, origin: null, content: Image(png, "image/png")));
        await using var db = database.CreateContext();
        Assert.False(await db.Items.AnyAsync(token));

        using var saved = await SendAsync(client, HttpMethod.Post, SaveImagePath, session, content: Image(png, "image/png"));
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        var result = await saved.Content.ReadFromJsonAsync<JsonElement>(token);
        Assert.Equal("Vault", result.GetProperty("tier").GetString());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("expiresAt").ValueKind);
        var item = await db.Items.AsNoTracking().SingleAsync(token);
        Assert.Equal(result.GetProperty("id").GetGuid(), item.Id);
        Assert.Equal(ItemKind.Image, item.Kind);
        Assert.Null(item.Url);
        Assert.Equal("image/png", await db.Assets.Select(asset => asset.MimeType).SingleAsync(token));
    }

    /// <summary>A URL save goes through the public fetch policy; blocked destinations are refused before any request.</summary>
    [Fact]
    public async Task DirectUrlSaveArchivesPublicPagesAndRefusesBlockedDestinations()
    {
        await using var database = await OwnerBootstrapTestDatabase.CreateAsync();
        using var blobs = new TestBlobDirectory();
        var token = TestCancellation;
        var fetched = new List<Uri>();
        using var origin = new UrlCaptureFixture(request =>
        {
            lock (fetched)
            {
                fetched.Add(request.RequestUri!);
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("<title>Harbor log</title><article><p>The tide turned at dawn and the boats left the harbor in a long line.</p></article>",
                    Encoding.UTF8, "text/html"),
            };
        });
        await using var app = Create(database, blobRoot: blobs.Path)
            .WithWebHostBuilder(builder => builder.ConfigureServices(services => services.AddSingleton(new PublicHttpFetcher(origin))));
        using var owner = new Browser(app);
        using var client = CreateReadClient(app);
        var (session, bearer) = await SignInAndPairAsync(owner);

        string[] blocked = ["https://127.0.0.1/admin", "http://[::1]/", "https://harbor.test:8443/log", "file:///etc/passwd", "https://user@harbor.test/"];
        foreach (var url in blocked)
        {
            await AssertStatusAsync(HttpStatusCode.BadRequest, SendAsync(client, HttpMethod.Post, SaveUrlPath, session, content: Json(new { url })));
        }
        await AssertStatusAsync(HttpStatusCode.Unauthorized, SendAsync(client, HttpMethod.Post, SaveUrlPath, null,
            content: Json(new { url = "https://harbor.test/log" }), bearer: bearer));
        await AssertStatusAsync(HttpStatusCode.Forbidden, SendAsync(client, HttpMethod.Post, SaveUrlPath, session, origin: "https://other.test",
            content: Json(new { url = "https://harbor.test/log" })));
        Assert.Empty(fetched);

        using var saved = await SendAsync(client, HttpMethod.Post, SaveUrlPath, session, content: Json(new { url = "https://harbor.test/log#today" }));
        Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
        var result = await saved.Content.ReadFromJsonAsync<JsonElement>(token);
        Assert.Equal("Vault", result.GetProperty("tier").GetString());
        Assert.Equal(new Uri("https://harbor.test/log"), Assert.Single(fetched));
        await using var db = database.CreateContext();
        var item = await db.Items.AsNoTracking().SingleAsync(token);
        Assert.Equal(("https://harbor.test/log", "Harbor log"), (item.CanonicalUrl, item.Title));
        Assert.NotNull(item.HtmlSnapshotBlob);
    }

    /// <summary>Reads the settings through the owner route.</summary>
    private static async Task<(int, bool)> ReadSettingsAsync(HttpClient client, string session)
    {
        using var response = await GetAsync(client, SettingsPath, session, TestCancellation);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return ReadSettings(await response.Content.ReadFromJsonAsync<JsonElement>(TestCancellation));
    }

    /// <summary>Extracts both settings from a response body.</summary>
    private static (int, bool) ReadSettings(JsonElement body) =>
        (body.GetProperty("streamTtlDays").GetInt32(), body.GetProperty("visualSnapshotsEnabled").GetBoolean());

    /// <summary>Wraps raw image bytes with a declared media type.</summary>
    private static ByteArrayContent Image(byte[] bytes, string type) => new(bytes) { Headers = { ContentType = new MediaTypeHeaderValue(type) } };
}
