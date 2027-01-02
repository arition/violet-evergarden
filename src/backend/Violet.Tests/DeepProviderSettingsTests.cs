using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Violet.Api;
using Violet.Infrastructure.Enrichment;
using Violet.Infrastructure.Persistence.Entities;
using Xunit;
using static Violet.Tests.DeepEnrichmentTests;
using static Violet.Tests.OwnerAuthTestHost;
using static Violet.Tests.OwnerCurationEndpointsTests;
using static Violet.Tests.WorkspaceReadEndpointsTests;

namespace Violet.Tests;

/// <summary>Checks provider management modes and the owner settings API.</summary>
public sealed class DeepProviderSettingsTests
{
    private const string SettingsPath = "/api/auth/deep-enrichment/settings";
    private const string RebuildPath = "/deep-enrichment/rebuild";
    private const string KeyedBase = "https://keyed-provider.invalid/v1/";
    private const string OtherKeyedBase = "https://other-provider.invalid/v1/";
    private const string SyntheticKey = "synthetic-provider-key-1";

    /// <summary>Defaults to owner management even when obsolete allowlist or HTTP flags remain configured.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OwnerManagesProvidersByDefault(bool hasLegacySettings)
    {
        var values = new Dictionary<string, string?>();
        if (hasLegacySettings)
        {
            values["OwnerSettings:AllowedBaseUrls:0"] = "invalid";
            values["OwnerSettings:AllowPrivateHttp"] = "invalid";
            values["Vision:AllowPrivateHttp"] = "true";
            values["Embeddings:AllowPrivateHttp"] = "true";
        }
        var settings = ResolveSettings(values);
        Assert.Equal(DeepProviderManagement.Owner, settings.Management);
        Assert.True(settings.Current.IsOwnerManaged);
        Assert.False(settings.Current.IsEnabled);
    }

    /// <summary>Deployment settings take precedence even if an old endpoint list remains.</summary>
    [Fact]
    public void ValidDeploymentControlsProviders()
    {
        var settings = ResolveSettings(new Dictionary<string, string?>
        {
            ["Revision"] = "3",
            ["Vision:BaseUrl"] = KeyedBase,
            ["Vision:Model"] = "vision",
            ["OwnerSettings:AllowedBaseUrls:0"] = OtherKeyedBase,
        });
        Assert.Equal(DeepProviderManagement.Deployment, settings.Management);
        Assert.False(settings.Current.IsOwnerManaged);
        Assert.True(settings.Current.IsEnabled);
    }

    /// <summary>Any invalid deployment provider key marks enrichment unavailable and keeps owner mode off.</summary>
    [Theory]
    [InlineData("Revision")]
    [InlineData("Vision:BaseUrl")]
    [InlineData("Vision:Model")]
    [InlineData("Vision:ApiKey")]
    [InlineData("Embeddings:BaseUrl")]
    [InlineData("Embeddings:Model")]
    [InlineData("Embeddings:ApiKey")]
    [InlineData("Embeddings:Dimensions")]
    [InlineData("Embeddings:SendDimensions")]
    public void InvalidDeploymentIsUnavailable(string key)
    {
        var settings = ResolveSettings(new Dictionary<string, string?> { [key] = "invalid" });
        Assert.Equal(DeepProviderManagement.Unavailable, settings.Management);
        Assert.False(settings.Current.IsOwnerManaged);
        Assert.False(settings.Current.IsEnabled);
    }

    /// <summary>
    /// A save activates a new revision on every owner-managed replica and re-indexes Vault text when the model changes. A replica
    /// started with an older deployment revision cannot rebuild or regain control.
    /// </summary>
    [Fact]
    public async Task OwnerSavedProvidersActivateReindexAndOutrankStaleDeployments()
    {
        await using var database = await OwnerBootstrapTestDatabase.CreateAsync();
        using var blobs = new TestBlobDirectory();
        using var keys = new KeyDirectory();
        using var timeout = BeginTestDeadline();
        var token = timeout.Token;
        await using var model = await MockModel.StartAsync((context, payload) =>
        {
            var isSecond = payload.GetProperty("model").GetString() == "second-model";
            return ReplyEmbeddingsAsync(context, payload, dimensions: isSecond ? 4 : 3, firstValue: isSecond ? 20 : 10);
        }, token);
        await using var app = CreateOwnerManagedApp(database, blobs.Path, keys.Path);
        using var owner = new Browser(app);
        using var client = CreateReadClient(app);
        var (session, bearer) = await SignInAndPairAsync(owner);

        var initial = await ReadSettingsAsync(client, session);
        Assert.Equal("Owner", initial.GetProperty("management").GetString());
        Assert.Equal("Off", initial.GetProperty("status").GetString());
        Assert.False(initial.TryGetProperty("allowedBaseUrls", out _));
        Assert.True(initial.GetProperty("canStoreApiKeys").GetBoolean());
        Assert.False(initial.GetProperty("sendsSearchQueries").GetBoolean());
        await AssertStatusAsync(HttpStatusCode.ServiceUnavailable, owner.PostAsync(RebuildPath));
        var page = await CaptureWebpageAsync(client, bearer, "https://owner-provider.test/page", "Vault", token);

        var first = await SaveAsync(client, session, new { embeddings = Embeddings(model.BaseUrl, "first-model", 3) });
        Assert.Equal("Active", first.GetProperty("status").GetString());
        Assert.True(first.GetProperty("sendsSearchQueries").GetBoolean());
        var firstRevision = first.GetProperty("revision").GetInt64();
        await using var db = database.CreateContext();
        var firstId = Assert.Single(await WaitForVectorsAsync(db, [page], dimensions: 3, firstValue: 10, token)).ModelId;

        await using var replica = CreateOwnerManagedApp(database, blobs.Path, keys.Path);
        using var replicaClient = CreateReadClient(replica);
        var mirrored = await ReadSettingsAsync(replicaClient, session);
        Assert.Equal(("Active", firstRevision), (mirrored.GetProperty("status").GetString(), mirrored.GetProperty("revision").GetInt64()));
        Assert.True(mirrored.GetProperty("sendsSearchQueries").GetBoolean());
        var replicaSettings = replica.Services.GetRequiredService<DeepEnrichmentSettings>();
        Assert.True(replicaSettings.Current.SendSearchQueries);

        // A query preference changes the revision across replicas without invalidating indexed vectors.
        var indexBeforeToggle = await db.Set<DeepIndexState>().AsNoTracking().SingleAsync(token);
        var toggled = await SaveAsync(client, session, new { embeddings = Embeddings(model.BaseUrl, "first-model", 3), sendsSearchQueries = false });
        var toggledRevision = toggled.GetProperty("revision").GetInt64();
        Assert.False(toggled.GetProperty("sendsSearchQueries").GetBoolean());
        Assert.True(toggledRevision > firstRevision);
        Assert.False((await ReadSettingsAsync(replicaClient, session)).GetProperty("sendsSearchQueries").GetBoolean());
        Assert.False(replicaSettings.Current.SendSearchQueries);
        var indexAfterToggle = await db.Set<DeepIndexState>().AsNoTracking().SingleAsync(token);
        Assert.Equal((indexBeforeToggle.Generation, firstId), (indexAfterToggle.Generation, indexAfterToggle.ModelId));

        var second = await SaveAsync(client, session, new { embeddings = Embeddings(model.BaseUrl, "second-model", 4) });
        var secondRevision = second.GetProperty("revision").GetInt64();
        Assert.True(secondRevision > toggledRevision);
        var secondId = Assert.Single(await WaitForVectorsAsync(db, [page], dimensions: 4, firstValue: 20, token)).ModelId;
        Assert.NotEqual(firstId, secondId);
        Assert.All(model.Requests, request => Assert.Null(request.Authorization));

        await using var stale = CreateDeploymentApp(database, blobs.Path, firstRevision, model.BaseUrl);
        using var staleOwner = new Browser(stale);
        await AssertStatusAsync(HttpStatusCode.NoContent, staleOwner.PostAsync("/login", new { password = Password }));
        await AssertStatusAsync(HttpStatusCode.ServiceUnavailable, staleOwner.PostAsync(RebuildPath));
        using var staleClient = CreateReadClient(stale);
        var staleView = await ReadSettingsAsync(staleClient, session);
        Assert.Equal(("Deployment", "Inactive"), (staleView.GetProperty("management").GetString(), staleView.GetProperty("status").GetString()));
        await AssertStatusAsync(HttpStatusCode.Conflict, SendAsync(staleClient, HttpMethod.Put, SettingsPath, session,
            content: Json(new { embeddings = Embeddings(model.BaseUrl, "first-model", 3) })));

        await AssertStatusAsync(HttpStatusCode.Accepted, owner.PostAsync(RebuildPath));
        using var replicaOwner = new Browser(replica);
        await AssertStatusAsync(HttpStatusCode.NoContent, replicaOwner.PostAsync("/login", new { password = Password }));
        await AssertStatusAsync(HttpStatusCode.Accepted, replicaOwner.PostAsync(RebuildPath));
        var state = await db.Set<DeepIndexState>().AsNoTracking().SingleAsync(token);
        Assert.Equal(secondRevision, state.Revision);
        Assert.Equal(secondId, state.ModelId);

        var off = await SaveAsync(client, session, new { sendsSearchQueries = true });
        Assert.False(off.GetProperty("sendsSearchQueries").GetBoolean());
        Assert.False((await ReadSettingsAsync(replicaClient, session)).GetProperty("sendsSearchQueries").GetBoolean());
        Assert.Equal("Off", off.GetProperty("status").GetString());
        await AssertStatusAsync(HttpStatusCode.ServiceUnavailable, owner.PostAsync(RebuildPath));
    }

    /// <summary>Keys are encrypted, never returned, kept only for the same endpoint, and unusable if moved to another one.</summary>
    [Fact]
    public async Task ProviderKeysAreWriteOnlyAndBoundToTheirEndpoint()
    {
        await using var database = await OwnerBootstrapTestDatabase.CreateAsync();
        using var blobs = new TestBlobDirectory();
        using var keys = new KeyDirectory();
        var token = TestCancellation;
        await using var app = CreateOwnerManagedApp(database, blobs.Path, keys.Path);
        using var owner = new Browser(app);
        using var client = CreateReadClient(app);
        var (session, _) = await SignInAndPairAsync(owner);
        var settings = app.Services.GetRequiredService<DeepEnrichmentSettings>();

        using (var saved = await SendAsync(client, HttpMethod.Put, SettingsPath, session,
            content: Json(new { vision = Vision(KeyedBase, "vision-a", "replace", SyntheticKey) })))
        {
            Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
            var text = await saved.Content.ReadAsStringAsync(token);
            Assert.DoesNotContain(SyntheticKey, text, StringComparison.Ordinal);
            Assert.True(JsonDocument.Parse(text).RootElement.GetProperty("vision").GetProperty("hasApiKey").GetBoolean());
        }
        var read = await ReadSettingsAsync(client, session);
        Assert.DoesNotContain(SyntheticKey, read.GetRawText(), StringComparison.Ordinal);
        Assert.Equal(KeyedBase, read.GetProperty("vision").GetProperty("baseUrl").GetString());
        await using var db = database.CreateContext();
        var stored = await db.DeepProviderSettings.AsNoTracking().SingleAsync(token);
        Assert.False(Encoding.UTF8.GetString(stored.VisionApiKey!).Contains(SyntheticKey, StringComparison.Ordinal));
        Assert.Equal(SyntheticKey, settings.Current.Vision!.ApiKey);

        var kept = await SaveAsync(client, session, new { vision = Vision(KeyedBase, "vision-b", "keep") });
        Assert.True(kept.GetProperty("vision").GetProperty("hasApiKey").GetBoolean());
        Assert.Equal(("vision-b", SyntheticKey), (settings.Current.Vision!.Model, settings.Current.Vision.ApiKey));

        object[] rejected =
        [
            new { vision = Vision(OtherKeyedBase, "vision-b", "keep") },
            new { vision = Vision("ftp://provider.invalid/v1", "vision-b", "replace", SyntheticKey) },
            new { vision = Vision(KeyedBase, " padded ", "keep") },
            new { vision = Vision(KeyedBase, "vision-b", "rotate") },
            new { vision = Vision(KeyedBase, "vision-b", "keep", SyntheticKey) },
            new { vision = Vision(KeyedBase, "vision-b", "replace", "has space") },
            new { vision = new { baseUrl = KeyedBase, model = "vision-b", dimensions = 3, apiKeyAction = "keep" } },
            new { embeddings = new { baseUrl = KeyedBase, model = "embed", dimensions = 4097, apiKeyAction = "clear" } },
            new { embeddings = new { baseUrl = "https://keyed-provider.invalid/v1?token=1", model = "embed", dimensions = 3, apiKeyAction = "clear" } },
        ];
        foreach (var body in rejected)
        {
            using var response = await SendAsync(client, HttpMethod.Put, SettingsPath, session, content: Json(body));
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.DoesNotContain(SyntheticKey, await response.Content.ReadAsStringAsync(token), StringComparison.Ordinal);
        }
        var unchanged = await db.DeepProviderSettings.AsNoTracking().SingleAsync(token);
        Assert.Equal((KeyedBase, "vision-b"), (unchanged.VisionBaseUrl, unchanged.VisionModel));

        // A ciphertext copied to another endpoint does not decrypt, so the stored settings are blocked instead of sending the key.
        await db.DeepProviderSettings.ExecuteUpdateAsync(update => update.SetProperty(row => row.VisionBaseUrl, OtherKeyedBase)
            .SetProperty(row => row.Revision, row => row.Revision + 1), token);
        Assert.Equal("Blocked", (await ReadSettingsAsync(client, session)).GetProperty("status").GetString());
        Assert.Null(settings.Current.Vision);

        var cleared = await SaveAsync(client, session, new { vision = Vision(OtherKeyedBase, "vision-c", "clear") });
        Assert.False(cleared.GetProperty("vision").GetProperty("hasApiKey").GetBoolean());
        Assert.Null((await db.DeepProviderSettings.AsNoTracking().SingleAsync(token)).VisionApiKey);

        var http = await SaveAsync(client, session, new { vision = Vision("http://localhost:9/v1", "vision-d", "replace", SyntheticKey) });
        Assert.Equal("http://localhost:9/v1/", http.GetProperty("vision").GetProperty("baseUrl").GetString());
        Assert.DoesNotContain(SyntheticKey, http.GetRawText(), StringComparison.Ordinal);
        Assert.Equal(SyntheticKey, settings.Current.Vision!.ApiKey);

        await AssertStatusAsync(HttpStatusCode.Unauthorized, SendAsync(client, HttpMethod.Put, SettingsPath, null,
            content: Json(new { vision = Vision(KeyedBase, "vision-d", "clear") })));
        await AssertStatusAsync(HttpStatusCode.Forbidden, SendAsync(client, HttpMethod.Put, SettingsPath, session, origin: null,
            content: Json(new { vision = Vision(KeyedBase, "vision-d", "clear") })));
        await AssertStatusAsync(HttpStatusCode.Forbidden, SendAsync(client, HttpMethod.Put, SettingsPath, session, origin: "https://other.test",
            content: Json(new { vision = Vision(KeyedBase, "vision-d", "clear") })));
        await AssertStatusAsync(HttpStatusCode.Unauthorized, SendAsync(client, HttpMethod.Get, SettingsPath, null, origin: null));
    }

    /// <summary>A missing key ring blocks saved credentials but still lets the owner clear them.</summary>
    [Fact]
    public async Task UnavailableKeyStorageFailsClosed()
    {
        await using var database = await OwnerBootstrapTestDatabase.CreateAsync();
        using var blobs = new TestBlobDirectory();
        using var keys = new KeyDirectory();
        await using (var app = CreateOwnerManagedApp(database, blobs.Path, keys.Path))
        {
            using var owner = new Browser(app);
            await AssertStatusAsync(HttpStatusCode.NoContent, owner.PostAsync("/login", new { password = Password }));
            using var client = CreateReadClient(app);
            await SaveAsync(client, owner[SessionCookie]!, new { embeddings = Embeddings(KeyedBase, "embed", 3, "replace", SyntheticKey) });
        }

        var occupiedKeyPath = Path.Combine(keys.Path, "not-a-directory");
        await File.WriteAllTextAsync(occupiedKeyPath, string.Empty, TestCancellation);
        await using var keyless = CreateOwnerManagedApp(database, blobs.Path, occupiedKeyPath);
        using var keylessOwner = new Browser(keyless);
        await AssertStatusAsync(HttpStatusCode.NoContent, keylessOwner.PostAsync("/login", new { password = Password }));
        using var keylessClient = CreateReadClient(keyless);
        var keylessSession = keylessOwner[SessionCookie]!;
        var keylessView = await ReadSettingsAsync(keylessClient, keylessSession);
        Assert.False(keylessView.GetProperty("canStoreApiKeys").GetBoolean());
        Assert.Equal("Blocked", keylessView.GetProperty("status").GetString());
        Assert.Null(keyless.Services.GetRequiredService<DeepEnrichmentSettings>().Current.Embeddings);
        await AssertStatusAsync(HttpStatusCode.ServiceUnavailable, keylessOwner.PostAsync(RebuildPath));
        await AssertStatusAsync(HttpStatusCode.Conflict, SendAsync(keylessClient, HttpMethod.Put, SettingsPath, keylessSession,
            content: Json(new { embeddings = Embeddings(KeyedBase, "embed", 3, "replace", SyntheticKey) })));
        var keylessSaved = await SaveAsync(keylessClient, keylessSession, new { embeddings = Embeddings(KeyedBase, "embed", 3, "clear") });
        Assert.Equal(("Active", false), (keylessSaved.GetProperty("status").GetString(),
            keylessSaved.GetProperty("embeddings").GetProperty("hasApiKey").GetBoolean()));
    }

    /// <summary>Deployment settings hide URL paths and stay read-only even when invalid.</summary>
    [Fact]
    public async Task DeploymentSettingsAreReadOnlyAndInvalidConfigurationIsUnavailable()
    {
        await using var database = await OwnerBootstrapTestDatabase.CreateAsync();
        using var blobs = new TestBlobDirectory();
        const string deploymentBaseUrl = "http://localhost:9/gateways/synthetic-path-token/v1/";
        await using var deployed = CreateDeploymentApp(database, blobs.Path, 3, deploymentBaseUrl);
        using var owner = new Browser(deployed);
        var (session, _) = await SignInAndPairAsync(owner);
        using var client = CreateReadClient(deployed);
        var view = await ReadSettingsAsync(client, session);
        Assert.DoesNotContain("synthetic-path-token", view.GetRawText(), StringComparison.Ordinal);
        Assert.Equal(("Deployment", 3L), (view.GetProperty("management").GetString(), view.GetProperty("revision").GetInt64()));
        var embeddings = view.GetProperty("embeddings");
        Assert.Equal(("http://localhost:9", "first-model", 3, false), (embeddings.GetProperty("baseUrl").GetString(),
            embeddings.GetProperty("model").GetString(), embeddings.GetProperty("dimensions").GetInt32(), embeddings.GetProperty("hasApiKey").GetBoolean()));
        Assert.False(view.TryGetProperty("allowedBaseUrls", out _));
        Assert.True(view.GetProperty("sendsSearchQueries").GetBoolean());
        await AssertStatusAsync(HttpStatusCode.Conflict, SendAsync(client, HttpMethod.Put, SettingsPath, session,
            content: Json(new { embeddings = Embeddings(deploymentBaseUrl, "other-model", 3) })));

        await using var invalid = CreateDeploymentApp(database, blobs.Path, 0, deploymentBaseUrl);
        using var invalidClient = CreateReadClient(invalid);
        var invalidView = await ReadSettingsAsync(invalidClient, session);
        Assert.Equal(("Unavailable", "Off"), (invalidView.GetProperty("management").GetString(), invalidView.GetProperty("status").GetString()));
        Assert.True(invalidView.GetProperty("sendsSearchQueries").GetBoolean());
        await AssertStatusAsync(HttpStatusCode.Conflict, SendAsync(invalidClient, HttpMethod.Put, SettingsPath, session,
            content: Json(new { embeddings = Embeddings(KeyedBase, "embed", 3, "clear") })));
    }

    /// <summary>Resolves startup settings without a database or access to the user's key ring.</summary>
    private static DeepEnrichmentSettings ResolveSettings(Dictionary<string, string?> values) =>
        new(values.GetValueOrDefault, new DeepProviderKeyRing(new ConfigurationBuilder().Build(), string.Empty, null), NullLogger.Instance);

    /// <summary>Isolates provider keys without setting any deployment providers.</summary>
    private static WebApplicationFactory<Program> CreateOwnerManagedApp(OwnerBootstrapTestDatabase database, string blobRoot, string keyDirectory) =>
        Create(database, blobRoot: blobRoot).WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["DeepEnrichment:OwnerSettings:KeyDirectory"] = keyDirectory,
            })));

    /// <summary>Configures a keyless deployment-managed embedding provider at the given revision.</summary>
    private static WebApplicationFactory<Program> CreateDeploymentApp(OwnerBootstrapTestDatabase database, string blobRoot, long revision,
        string baseUrl) => Create(database, blobRoot: blobRoot).WithWebHostBuilder(builder =>
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DeepEnrichment:Revision"] = revision.ToString(CultureInfo.InvariantCulture),
            ["DeepEnrichment:Embeddings:BaseUrl"] = baseUrl,
            ["DeepEnrichment:Embeddings:Model"] = "first-model",
            ["HybridSearch:AllowExternalQueryEmbeddings"] = "true",
            ["DeepEnrichment:Embeddings:Dimensions"] = "3",
            ["DeepEnrichment:Embeddings:SendDimensions"] = "true",
        })));

    /// <summary>Builds a request payload for the text embedding provider, clearing any stored key by default.</summary>
    private static object Embeddings(string baseUrl, string model, int dimensions, string apiKeyAction = "clear", string? apiKey = null) =>
        new { baseUrl, model, dimensions, sendDimensions = true, apiKeyAction, apiKey };

    /// <summary>Builds a request payload for the vision provider.</summary>
    private static object Vision(string baseUrl, string model, string apiKeyAction, string? apiKey = null) =>
        new { baseUrl, model, apiKeyAction, apiKey };

    /// <summary>Saves provider settings and returns the updated view JSON.</summary>
    private static async Task<JsonElement> SaveAsync(HttpClient client, string session, object body)
    {
        using var response = await SendAsync(client, HttpMethod.Put, SettingsPath, session, content: Json(body));
        var text = await response.Content.ReadAsStringAsync(TestCancellation);
        Assert.True(response.StatusCode == HttpStatusCode.OK, $"Expected 200; received {response.StatusCode}: {text}");
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    /// <summary>Reads the provider settings view through the owner route.</summary>
    private static async Task<JsonElement> ReadSettingsAsync(HttpClient client, string session)
    {
        using var response = await GetAsync(client, SettingsPath, session, TestCancellation);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        return await response.Content.ReadFromJsonAsync<JsonElement>(TestCancellation);
    }
}
