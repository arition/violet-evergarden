using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Pgvector;
using Violet.Infrastructure.Enrichment;
using Violet.Infrastructure.Ingestion;
using Violet.Infrastructure.Persistence;
using Violet.Infrastructure.Persistence.Entities;
using Violet.Infrastructure.Search;
using Xunit;
using static Violet.Tests.DeepEnrichmentTests;
using static Violet.Tests.LocalEnrichmentTests;
using static Violet.Tests.OwnerAuthTestHost;
using static Violet.Tests.WorkspaceReadEndpointsTests;

namespace Violet.Tests;

/// <summary>Tests owner search against PostgreSQL with pinned local models and disposable loopback providers.</summary>
[Collection("Local model inference")]
public sealed class HybridSearchTests(ITestOutputHelper output)
{
    private const string SearchPath = "/api/search";
    private const string AppleQuery = "a shiny red apple with a green leaf";
    private const string SourceUrl = "https://library.test/folio";

    /// <summary>Only the setting for the active management mode controls query sharing.</summary>
    [Theory]
    [InlineData(true, true, false, true)]
    [InlineData(true, false, true, false)]
    [InlineData(false, true, false, false)]
    [InlineData(false, false, true, true)]
    public void QuerySharingUsesActiveManagementMode(bool isOwnerManaged, bool canOwnerSendQueries, bool canDeploymentSendQueries, bool expected)
    {
        var search = new HybridSearchOptions(key => key == "AllowExternalQueryEmbeddings" ? canDeploymentSendQueries.ToString() : null);
        var deepEnrichment = new DeepEnrichmentOptions(_ => null) { IsOwnerManaged = isOwnerManaged, SendSearchQueries = canOwnerSendQueries };

        Assert.Equal(expected, search.CanSendSearchQueries(deepEnrichment));
    }

    /// <summary>Owner changes affect the next search without scheduling or replacing the Vault embedding.</summary>
    [Fact]
    public async Task OwnerCanToggleQueryEmbeddingsWithoutReindexingVaultItems()
    {
        await using var database = await OwnerBootstrapTestDatabase.CreateAsync();
        using var blobs = new TestBlobDirectory();
        using var keys = new KeyDirectory();
        using var timeout = BeginTestDeadline();
        var token = timeout.Token;
        await using var model = await MockModel.StartAsync((context, payload) =>
            ReplyEmbeddingsAsync(context, payload, dimensions: 2, firstValue: 1), token);
        await using var app = CreateApp(database, blobs.Path, keyDirectory: keys.Path);
        using var owner = new Browser(app);
        using var client = CreateReadClient(app);
        var (session, bearer) = await SignInAndPairAsync(owner);
        var embeddings = new { baseUrl = ProviderUrl(model), model = "mock-embeddings", dimensions = 2, apiKeyAction = "clear" };

        Task SaveQueryToggleAsync(bool sendsSearchQueries) => AssertStatusAsync(HttpStatusCode.OK,
            OwnerCurationEndpointsTests.SendAsync(client, HttpMethod.Put, "/api/auth/deep-enrichment/settings", session,
                content: JsonContent.Create(new { embeddings, sendsSearchQueries })));

        await SaveQueryToggleAsync(false);
        var page = await CaptureWebpageAsync(client, bearer, SourceUrl, "Vault", token);
        await using var db = database.CreateContext();
        var vector = Assert.Single(await WaitForVectorsAsync(db, [page], dimensions: 2, firstValue: 1, token));
        var generations = db.Set<DeepIndexState>().Select(state => state.Generation);
        var generation = await generations.SingleAsync(token);
        var indexingRequests = model.Requests.Length;

        foreach (var isEnabled in new[] { true, false })
        {
            await SaveQueryToggleAsync(isEnabled);
            var hits = await SearchAsync(client, session, AppleQuery);
            Assert.Equal(isEnabled, hits.Any(hit => hit.Id == page));
            var queryRequest = Assert.Single(model.Requests.Skip(indexingRequests));
            Assert.Equal(new[] { AppleQuery }, ReadInputs(queryRequest.Payload));
            Assert.Equal(generation, await generations.SingleAsync(token));
            Assert.Equal(EnrichmentJobState.Completed, await db.EnrichmentJobs.Where(job => job.ItemId == page)
                .Select(job => job.State).SingleAsync(token));
            Assert.Equal(vector.Id, await db.TextEmbeddings.Select(row => row.Id).SingleAsync(token));
        }
    }

    /// <summary>Fuses all three signals, ranks an uncaptioned image, and keeps the matching shared preview and source.</summary>
    [Fact]
    public async Task TextSearchFusesFtsSiglipAndDeepEmbeddingsByItem()
    {
        var models = Environment.GetEnvironmentVariable("VIOLET_TEST_LOCAL_MODELS");
        Assert.SkipUnless(!string.IsNullOrWhiteSpace(models), "Set VIOLET_TEST_LOCAL_MODELS to the verified local model directory.");
        await using var database = await OwnerBootstrapTestDatabase.CreateAsync();
        using var blobs = new TestBlobDirectory();
        var token = TestCancellation;
        await using var model = await MockModel.StartAsync((context, payload) =>
            ReplyAsync(context, ReadInputs(payload).Single() == AppleQuery ? [1, 0] : [1]), token);
        await using var app = CreateApp(database, blobs.Path, ProviderUrl(model), canSendQueryEmbeddings: true, models: models);
        using var owner = new Browser(app);
        using var client = CreateReadClient(app);
        var (session, _) = await SignInAndPairAsync(owner);
        await using var scope = app.Services.CreateAsyncScope();
        var capture = scope.ServiceProvider.GetRequiredService<CaptureService>();
        var now = DateTimeOffset.UtcNow;
        var appleBytes = await ReadFixtureAsync("apple.png", token);
        var sourcePageId = (await capture.SaveWebpageAsync(new WebpageCaptureRequest("Stream", SourceUrl, null, null,
            AppleQuery, null, [new PageImageInput(null, appleBytes, "Embedded", null)], null, null), token)).Id;
        var appleItemId = (await capture.SaveImageAsync(new ImageCaptureRequest("Stream", null, appleBytes,
            "https://media.test/one.png", null, SourceUrl, null, null), token)).Id;
        const string uncapturedUrl = "https://uncaptured.test/folio";
        var carItemId = (await capture.SaveImageAsync(new ImageCaptureRequest("Stream", null, await ReadFixtureAsync("car.png", token),
            "https://media.test/two.png", null, uncapturedUrl, null, null), token)).Id;
        await using var db = database.CreateContext();
        using var localDeadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        localDeadline.CancelAfter(TimeSpan.FromSeconds(30));
        await WaitForLocalJobsAsync(db, 2, localDeadline.Token);
        var assetId = await db.Items.Where(item => item.Id == appleItemId).Select(item => item.PrimaryAssetId!.Value).SingleAsync(token);
        var appleAsset = await db.Assets.SingleAsync(asset => asset.Id == assetId, token);
        var deepOnly = Page("Orchard records", StorageTier.Vault, now.AddMinutes(1));
        var lexicalOnly = Page(AppleQuery, StorageTier.Stream, now.AddMinutes(2));
        var modelId = await ActivateAsync(scope.ServiceProvider, token);
        db.Items.AddRange(deepOnly, lexicalOnly);
        AddChunk(db, deepOnly.Id, modelId, 0, [1, 0]);
        AddChunk(db, sourcePageId, modelId, 0, [0.9f, 0.1f]);
        // More closer asset rows than one signal can return must not crowd out another item.
        for (var index = 1; index <= 55; index++)
        {
            var extra = new Asset
            {
                Id = Guid.Parse($"ffffffff-ffff-ffff-ffff-{index:x12}"),
                Sha256 = $"{index:x64}",
                MimeType = "image/png",
                Width = 1,
                Height = 1,
                ByteSize = 1,
                LocalSiglipVec = appleAsset.LocalSiglipVec,
            };
            db.AddRange(extra, new ItemAsset { ItemId = sourcePageId, AssetId = extra.Id, Role = AssetRole.Embedded });
        }
        await db.SaveChangesAsync(token);
        Assert.Equal(new[] { lexicalOnly.Id, sourcePageId }, (await SearchAsync(client, session, AppleQuery, isKeywordMode: true)).Select(hit => hit.Id));
        Assert.Empty(model.Requests);

        var hits = await SearchAsync(client, session, AppleQuery);
        Assert.Equal(sourcePageId, hits[0].Id);
        Assert.Equal(5, hits.Length);
        Assert.Equal(hits.Length, hits.Select(hit => hit.Id).Distinct().Count());
        Assert.Contains(hits, hit => hit.Id == deepOnly.Id);
        Assert.True(Array.FindIndex(hits, hit => hit.Id == appleItemId) < Array.FindIndex(hits, hit => hit.Id == carItemId));
        Assert.Equal(new SearchPreview(assetId, appleAsset.Width, appleAsset.Height, true), hits[0].Preview);
        var appleHit = Assert.Single(hits, hit => hit.Id == appleItemId);
        Assert.Equal((sourcePageId, SourceUrl, hits[0].Preview), (appleHit.SourcePageId, appleHit.SourcePageUrl, appleHit.Preview));
        var carHit = Assert.Single(hits, hit => hit.Id == carItemId);
        Assert.Null(carHit.SourcePageId);
        Assert.Equal(uncapturedUrl, carHit.SourcePageUrl);
        Assert.Equal(new[] { AppleQuery }, ReadInputs(Assert.Single(model.Requests).Payload));

        var withoutDeep = await SearchAsync(client, session, "a blue car with black wheels");
        Assert.Equal(carItemId, withoutDeep[0].Id);
        Assert.DoesNotContain(withoutDeep, hit => hit.Id == deepOnly.Id);
    }

    /// <summary>Counts each deep item once, rejects other vector spaces, and invalidates replies across generation changes.</summary>
    [Fact]
    public async Task SearchUsesActiveDimensionsAndDiscardsAnInFlightReplyAfterRebuildOrSwitch()
    {
        await using var database = await OwnerBootstrapTestDatabase.CreateAsync();
        var token = TestCancellation;
        Func<Task>? changeGeneration = null;
        await using var model = await MockModel.StartAsync(async (context, payload) =>
        {
            if (changeGeneration is { } change)
            {
                await change();
            }
            await ReplyAsync(context, payload.GetProperty("model").GetString() == "mock-next" ? [0, 1, 0] : [1, 0]);
        }, token);
        await using var app = CreateApp(database, null, ProviderUrl(model), canSendQueryEmbeddings: true);
        using var owner = new Browser(app);
        using var client = CreateReadClient(app);
        var (session, _) = await SignInAndPairAsync(owner);
        await using var scope = app.Services.CreateAsyncScope();
        var index = scope.ServiceProvider.GetRequiredService<DeepEnrichmentIndex>();
        var modelId = await ActivateAsync(scope.ServiceProvider, token);
        await using var db = database.CreateContext();
        var now = DateTimeOffset.UtcNow;
        var fused = Page("neutrino", StorageTier.Vault, now.AddMinutes(-1));
        var lexical = Page("neutrino", StorageTier.Vault, now);
        var semantic = Page("oscillation", StorageTier.Vault, now);
        var wrongDimension = Page("wrong dimension", StorageTier.Vault, now);
        var previous = Page("inactive model", StorageTier.Vault, now);
        var next = Page("new model", StorageTier.Vault, now);
        db.Items.AddRange(fused, lexical, semantic, wrongDimension, previous, next);
        for (var chunk = 0; chunk < 55; chunk++)
        {
            AddChunk(db, fused.Id, modelId, chunk, [1, 0]);
        }
        AddChunk(db, semantic.Id, modelId, 0, [0.9f, 0.1f]);
        AddChunk(db, wrongDimension.Id, modelId, 0, [1, 0, 0]);
        AddChunk(db, previous.Id, "inactive-model-id", 0, [1, 0]);
        var nextOptions = new DeepEnrichmentOptions(key => key switch
        {
            "Revision" => "2",
            "Embeddings:BaseUrl" => ProviderUrl(model),
            "Embeddings:Model" => "mock-next",
            "Embeddings:Dimensions" => "3",
            _ => null,
        });
        AddChunk(db, next.Id, nextOptions.EmbeddingModelId!, 0, [0, 1, 0]);
        await db.SaveChangesAsync(token);
        var keywordOrder = new[] { lexical.Id, fused.Id };
        var hybridOrder = new[] { fused.Id, lexical.Id, semantic.Id };
        Assert.Equal(keywordOrder, (await SearchAsync(client, session, "neutrino", isKeywordMode: true)).Select(hit => hit.Id));
        Assert.Equal(hybridOrder, (await SearchAsync(client, session, "neutrino")).Select(hit => hit.Id));

        var wasRebuilt = false;
        changeGeneration = async () => wasRebuilt = await index.RequestRebuildAsync(token);
        Assert.Equal(keywordOrder, (await SearchAsync(client, session, "neutrino")).Select(hit => hit.Id));
        Assert.True(wasRebuilt);
        changeGeneration = null;
        Assert.Equal(hybridOrder, (await SearchAsync(client, session, "neutrino")).Select(hit => hit.Id));

        changeGeneration = () => new DeepEnrichmentIndex(db, nextOptions).ReconcileAsync(token);
        Assert.Equal(keywordOrder, (await SearchAsync(client, session, "neutrino")).Select(hit => hit.Id));
        changeGeneration = null;
        var sentCount = model.Requests.Length;
        Assert.Equal(keywordOrder, (await SearchAsync(client, session, "neutrino")).Select(hit => hit.Id));
        Assert.Equal(sentCount, model.Requests.Length);
        await using var replacement = CreateApp(database, null, ProviderUrl(model), canSendQueryEmbeddings: true, isNextModel: true);
        using var replacementClient = CreateReadClient(replacement);
        Assert.Equal(next.Id, Assert.Single(await SearchAsync(replacementClient, session, "unlexicalized")).Id);
    }

    /// <summary>Indexing configuration alone sends no query; a slow or malformed provider never hides local keyword results.</summary>
    [Fact]
    public async Task ProviderOptInAndDeadlineDoNotDelayKeywordSearch()
    {
        await using var database = await OwnerBootstrapTestDatabase.CreateAsync();
        var token = TestCancellation;
        using var missingModels = new TestBlobDirectory();
        using var blobs = new TestBlobDirectory();
        var slowStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var model = await MockModel.StartAsync(async (context, payload) =>
        {
            if (ReadInputs(payload).Contains("periwinkle", StringComparer.Ordinal))
            {
                slowStarted.TrySetResult();
                await Task.Delay(Timeout.InfiniteTimeSpan, context.RequestAborted);
            }
            else
            {
                await ReplyAsync(context, [1]); // The configured model requires two dimensions.
            }
        }, token);
        await using var offline = CreateApp(database, blobs.Path, ProviderUrl(model), models: missingModels.Path);
        using var owner = new Browser(offline);
        using var client = CreateReadClient(offline);
        var (session, _) = await SignInAndPairAsync(owner);
        await using var scope = offline.Services.CreateAsyncScope();
        var modelId = await ActivateAsync(scope.ServiceProvider, token);
        await using var db = database.CreateContext();
        var item = Page("periwinkle heliotrope", StorageTier.Vault, DateTimeOffset.UtcNow);
        db.Items.Add(item);
        AddChunk(db, item.Id, modelId, 0, [1, 0]);
        await db.SaveChangesAsync(token);
        Assert.Equal(item.Id, Assert.Single(await SearchAsync(client, session, "periwinkle")).Id);
        Assert.Empty(model.Requests);

        await using var online = CreateApp(database, null, ProviderUrl(model), canSendQueryEmbeddings: true);
        using var onlineClient = CreateReadClient(online);
        Assert.Equal(item.Id, Assert.Single(await SearchAsync(onlineClient, session, "heliotrope")).Id);
        Assert.Equal(new[] { "heliotrope" }, ReadInputs(Assert.Single(model.Requests).Payload));
        var elapsed = Stopwatch.StartNew();
        var hybridPending = SearchAsync(onlineClient, session, "periwinkle");
        await slowStarted.Task.WaitAsync(TimeSpan.FromSeconds(3), token);
        Assert.Equal(item.Id, Assert.Single(await SearchAsync(onlineClient, session, "periwinkle", isKeywordMode: true)).Id);
        Assert.Equal(item.Id, Assert.Single(await hybridPending).Id);
        output.WriteLine($"Hybrid search with a stalled provider: {elapsed.Elapsed.TotalMilliseconds:F1} ms");
        Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(2), $"Fallback took {elapsed.Elapsed}.");
        Assert.Equal(2, model.Requests.Length);
    }

    /// <summary>The configurable Vault multiplier affects hybrid ranking without changing the keyword contract or result cap.</summary>
    [Fact]
    public async Task VaultBoostIsConfigurableAndBoundedSearchOrderIsRepeatable()
    {
        await using var database = await OwnerBootstrapTestDatabase.CreateAsync();
        await using var defaultApp = Create(database);
        using var owner = new Browser(defaultApp);
        using var client = CreateReadClient(defaultApp);
        var (session, _) = await SignInAndPairAsync(owner);
        await using var db = database.CreateContext();
        var now = DateTimeOffset.UtcNow;
        var stream = Page("blueprint", StorageTier.Stream, now);
        var vault = Page("blueprint", StorageTier.Vault, now.AddMinutes(-1));
        db.Items.AddRange(stream, vault);
        db.Items.AddRange(Enumerable.Range(2, 55).Select(index => Page("blueprint", StorageTier.Stream, now.AddMinutes(-index))));
        await db.SaveChangesAsync(TestCancellation);
        var boosted = await SearchAsync(client, session, "blueprint");
        Assert.Equal(50, boosted.Length);
        Assert.Equal(vault.Id, boosted[0].Id);
        Assert.Equal(boosted.Select(hit => hit.Id), (await SearchAsync(client, session, "blueprint")).Select(hit => hit.Id));
        var keyword = await SearchAsync(client, session, "blueprint", isKeywordMode: true);
        Assert.Equal(stream.Id, keyword[0].Id);
        foreach (var invalid in new[] { "q=blueprint&mode=keyword&mode=keyword", "q=blueprint&mode=visual", "q=%00",
            "q=" + new string('a', 513) })
        {
            await AssertStatusAsync(HttpStatusCode.BadRequest, GetAsync(client, $"{SearchPath}?{invalid}", session, TestCancellation));
        }
        await using var noBoost = CreateApp(database, null, boost: "1");
        using var noBoostClient = CreateReadClient(noBoost);
        Assert.Equal(keyword.Select(hit => hit.Id), (await SearchAsync(noBoostClient, session, "blueprint")).Select(hit => hit.Id));
    }

    /// <summary>Rejects invalid HybridSearch settings when booting the API host.</summary>
    [Theory]
    [InlineData("AllowExternalQueryEmbeddings", "maybe")]
    [InlineData("VaultBoost", "0.9")]
    [InlineData("VaultBoost", "2.1")]
    [InlineData("VaultBoost", "NaN")]
    public void InvalidHybridSearchSettingsStopStartup(string setting, string value)
    {
        using var app = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, config) =>
                config.AddInMemoryCollection(new Dictionary<string, string?> { [$"HybridSearch:{setting}"] = value })));
        Assert.Throws<InvalidOperationException>(() => app.CreateClient());
    }

    /// <summary>Search previews open only as owner-authenticated, verified WebP derivatives over canonical HTTPS.</summary>
    [Fact]
    public async Task ThumbnailUsesOwnerSessionAndRejectsCorruptedBlobs()
    {
        await using var database = await OwnerBootstrapTestDatabase.CreateAsync();
        using var blobs = new TestBlobDirectory();
        await using var app = Create(database, blobRoot: blobs.Path);
        using var owner = new Browser(app);
        using var client = CreateReadClient(app);
        var (session, bearer) = await SignInAndPairAsync(owner);
        var token = TestCancellation;
        var original = CreatePng();
        var image = await CaptureImageAsync(client, bearer, "https://library.test/linocut.png", "Stream", original, token);
        var hit = Assert.Single(await SearchAsync(client, session, "linocut"));
        Assert.Equal(image, hit.Id);
        var preview = Assert.IsType<SearchPreview>(hit.Preview);
        Assert.Equal((12, 12, true), (preview.Width, preview.Height, preview.HasThumbnail));
        var path = $"/api/media/{preview.AssetId:D}/thumbnail";
        await AssertStatusAsync(HttpStatusCode.Unauthorized, GetAsync(client, path, null, token, bearer: bearer));
        await AssertStatusAsync(HttpStatusCode.Forbidden, GetAsync(client, "http://violet.test" + path, session, token));
        await AssertStatusAsync(HttpStatusCode.Forbidden, GetAsync(client, path, session, token, origin: "https://other.test"));
        await AssertStatusAsync(HttpStatusCode.NotFound, GetAsync(client, $"/api/media/{Guid.NewGuid():D}/thumbnail", session, token));
        using var response = await GetAsync(client, path, session, token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("image/webp", response.Content.Headers.ContentType?.MediaType);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Equal("nosniff", Assert.Single(response.Headers.GetValues("X-Content-Type-Options")));
        Assert.Equal("same-origin", Assert.Single(response.Headers.GetValues("Cross-Origin-Resource-Policy")));
        var bytes = await response.Content.ReadAsByteArrayAsync(token);
        Assert.Equal("WEBP"u8.ToArray(), bytes[8..12]);
        await using var db = database.CreateContext();
        var digest = await db.Assets.Select(asset => asset.ThumbnailBlob!).SingleAsync(token);
        // Leave the header intact: digest verification must still reject a modified payload.
        bytes[^1] ^= 1;
        await File.WriteAllBytesAsync(Path.Combine(blobs.Path, digest[..2], digest[2..4], digest), bytes, token);
        await AssertStatusAsync(HttpStatusCode.NotFound, GetAsync(client, path, session, token));
    }

    /// <summary>Creates an unconstrained lexical fixture without triggering background provider calls.</summary>
    private static Item Page(string title, StorageTier tier, DateTimeOffset now) => new()
    {
        Id = Guid.NewGuid(),
        Kind = ItemKind.Webpage,
        Title = title,
        Tier = tier,
        CapturedAt = now,
        ExpiresAt = tier == StorageTier.Stream ? now.AddDays(30) : null,
    };

    /// <summary>Stores a controlled vector so each signal's ordering is distinguishable.</summary>
    private static void AddChunk(VioletDbContext db, Guid id, string model, int chunk, float[] vector) => db.TextEmbeddings.Add(new TextEmbedding
    {
        Id = Guid.NewGuid(),
        ItemId = id,
        ModelId = model,
        ChunkIndex = chunk,
        Dimensions = vector.Length,
        Embedding = new Vector(vector),
    });

    /// <summary>Activates the test deployment before populating rows, without waiting for the worker poll.</summary>
    private static async Task<string> ActivateAsync(IServiceProvider services, CancellationToken token)
    {
        await services.GetRequiredService<DeepEnrichmentIndex>().ReconcileAsync(token);
        return services.GetRequiredService<DeepEnrichmentOptions>().EmbeddingModelId!;
    }

    /// <summary>Configures only local model endpoints and uses the app's session policy.</summary>
    private static WebApplicationFactory<Program> CreateApp(OwnerBootstrapTestDatabase database, string? root, string? provider = null,
        bool? canSendQueryEmbeddings = null, string? models = null, bool isNextModel = false, string? boost = null,
        string? keyDirectory = null) =>
        Create(database, blobRoot: root).WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["LocalEnrichment:ModelDirectory"] = models,
                ["DeepEnrichment:OwnerSettings:KeyDirectory"] = keyDirectory,
                ["DeepEnrichment:Revision"] = provider is null ? null : isNextModel ? "2" : "1",
                ["DeepEnrichment:Embeddings:BaseUrl"] = provider,
                ["DeepEnrichment:Embeddings:Model"] = provider is null ? null : isNextModel ? "mock-next" : "mock-embeddings",
                ["DeepEnrichment:Embeddings:Dimensions"] = provider is null ? null : isNextModel ? "3" : "2",
                ["HybridSearch:AllowExternalQueryEmbeddings"] = canSendQueryEmbeddings?.ToString(),
                ["HybridSearch:VaultBoost"] = boost,
            })));

    /// <summary>Uses the listener address directly so the search deadline does not include an IPv6 connection attempt.</summary>
    private static string ProviderUrl(MockModel model) => new UriBuilder(model.BaseUrl) { Host = "127.0.0.1" }.Uri.AbsoluteUri;

    /// <summary>Returns a mock embedding response without sharing the query with a provider outside the test.</summary>
    private static Task ReplyAsync(HttpContext context, float[] embedding) =>
        context.Response.WriteAsJsonAsync(new { data = new[] { new { index = 0, embedding } } }, context.RequestAborted);

    /// <summary>Reads ordered owner search results from the live API response.</summary>
    private static async Task<HybridHit[]> SearchAsync(HttpClient client, string session, string term, bool isKeywordMode = false)
    {
        using var response = await GetAsync(client, $"{SearchPath}?q={Uri.EscapeDataString(term)}{(isKeywordMode ? "&mode=keyword" : "")}",
            session, TestCancellation);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<HybridHit[]>(TestCancellation))!;
    }
}
