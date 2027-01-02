using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Pgvector;
using Violet.Infrastructure.Curation;
using Violet.Infrastructure.Enrichment;
using Violet.Infrastructure.Ingestion;
using Violet.Infrastructure.Persistence;
using Violet.Infrastructure.Persistence.Entities;
using Violet.Infrastructure.Search;
using Xunit;
using static Violet.Tests.OwnerAuthTestHost;
using static Violet.Tests.WorkspaceReadEndpointsTests;

namespace Violet.Tests;

/// <summary>Exercises the hosted pass against disposable PostgreSQL and synthetic loopback model endpoints.</summary>
public sealed class DeepEnrichmentTests
{
    private const string RebuildPath = "/deep-enrichment/rebuild";
    private const string VisionRoute = "/v1/chat/completions";
    private const string EmbeddingRoute = "/v1/embeddings";
    private const string Caption = "A vermilion lighthouse and its slanted shadow sit above a choppy teal sea.";
    private static readonly string[] VisionTags = ["etching", "seascape"];

    /// <summary>A redirect must not replay a keyed HTTP request against another route.</summary>
    [Fact]
    public async Task HttpBearerRequestStopsAtRedirect()
    {
        using var deadline = BeginTestDeadline();
        await using var model = await MockModel.StartAsync((context, _) =>
        {
            context.Response.Redirect(EmbeddingRoute, permanent: false, preserveMethod: true);
            return Task.CompletedTask;
        }, deadline.Token);
        using var client = new OpenAiDeepClient();
        var options = CreateClientOptions(model.BaseUrl);
        await Assert.ThrowsAsync<InvalidDataException>(() => client.DescribeAsync(options, [1], deadline.Token));
        var request = Assert.Single(model.Requests);
        Assert.Equal(VisionRoute, request.Path);
        Assert.Equal("Bearer synthetic-key", request.Authorization);
    }

    /// <summary>Valid JSON padded past either route's byte limit must fail before parsing.</summary>
    [Fact]
    public async Task ProviderResponseSizesAreBounded()
    {
        using var deadline = BeginTestDeadline();
        await using var model = await MockModel.StartAsync((context, _) =>
        {
            var isVision = context.Request.Path == VisionRoute;
            var padding = new string(' ', isVision ? 32 * 1024 : 2 * 1024 * 1024);
            var json = isVision
                ? """{"choices":[{"message":{"content":"{\"description\":\"ok\",\"tags\":[]}"}}]}"""
                : """{"data":[{"index":0,"embedding":[1]}]}""";
            context.Response.ContentType = "application/json";
            return context.Response.WriteAsync(json + padding, context.RequestAborted);
        }, deadline.Token);
        using var client = new OpenAiDeepClient();
        var options = CreateClientOptions(model.BaseUrl);
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => client.DescribeAsync(options, [1], deadline.Token));
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => client.EmbedAsync(options, ["text"], deadline.Token));
        Assert.Equal([VisionRoute, EmbeddingRoute], model.Requests.Select(request => request.Path));
        Assert.All(model.Requests, request => Assert.Equal("Bearer synthetic-key", request.Authorization));
    }

    /// <summary>Configures both operations on the same loopback server without legacy HTTP flags.</summary>
    private static DeepEnrichmentOptions CreateClientOptions(string baseUrl) => new(name => name switch
    {
        "Revision" or "Embeddings:Dimensions" => "1",
        "Vision:BaseUrl" or "Embeddings:BaseUrl" => baseUrl,
        "Vision:Model" or "Embeddings:Model" => "mock",
        "Vision:ApiKey" or "Embeddings:ApiKey" => "synthetic-key",
        _ => null,
    });

    /// <summary>Only Vault input reaches the mock; captions, searchable tags and ordered chunk vectors commit after both calls.</summary>
    [Fact]
    public async Task VaultEnrichmentStoresSearchableCaptionAiTagsAndChunkVectors()
    {
        await using var database = await OwnerBootstrapTestDatabase.CreateAsync();
        using var blobs = new TestBlobDirectory();
        using var timeout = BeginTestDeadline();
        var token = timeout.Token;
        var visionSeen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseVision = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var model = await MockModel.StartAsync(async (context, payload) =>
        {
            if (context.Request.Path == VisionRoute)
            {
                visionSeen.TrySetResult();
                await releaseVision.Task.WaitAsync(context.RequestAborted);
                await ReplyVisionAsync(context);
            }
            else
            {
                await ReplyEmbeddingsAsync(context, payload, dimensions: 3, firstValue: 10);
            }
        }, token);
        await using var app = CreateApp(database, blobs.Path, 1, model.BaseUrl, model.BaseUrl, 3);
        using var owner = new Browser(app);
        using var client = CreateReadClient(app);
        var (_, bearer) = await SignInAndPairAsync(owner);
        await using var db = database.CreateContext();
        var bytes = CreatePng();
        const string imageUrl = "https://capture.invalid/pixel.png";
        var image = await CaptureImageAsync(client, bearer, imageUrl, "Stream", bytes, token);
        await using var scope = app.Services.CreateAsyncScope();
        var capture = scope.ServiceProvider.GetRequiredService<CaptureService>();
        var markdown = "# Coast chart\n\n" + string.Concat(Enumerable.Repeat("🌲", 1200)) + " shore-end";
        var page = (await capture.SaveWebpageAsync(new WebpageCaptureRequest("Vault", "https://capture.invalid/page", null, null,
            null, markdown, null, "<!DOCTYPE html><html><body>Fixture</body></html>", null), token)).Id;
        var pageVectors = await WaitForVectorsAsync(db, [page], dimensions: 3, firstValue: 10, token);
        Assert.False(visionSeen.Task.IsCompleted);
        var pageRequest = Assert.Single(model.Requests);
        Assert.Equal(EmbeddingRoute, pageRequest.Path);
        Assert.Equal("shared-wire-model", pageRequest.Payload.GetProperty("model").GetString());
        Assert.Equal(3, pageRequest.Payload.GetProperty("dimensions").GetInt32());
        var chunks = ReadInputs(pageRequest.Payload);
        Assert.Equal(3, chunks.Length);
        Assert.StartsWith("# Coast chart", chunks[0], StringComparison.Ordinal);
        Assert.EndsWith("shore-end", chunks[^1], StringComparison.Ordinal);
        Assert.All(chunks, chunk => Assert.InRange(Encoding.UTF8.GetByteCount(chunk), 1, 2000));
        (int Index, float Value)[] orderedVectors = [(0, 10f), (1, 11f), (2, 12f)];
        Assert.Equal(orderedVectors, pageVectors.Select(row => (row.ChunkIndex, row.Embedding.ToArray()[0])));
        Assert.True(await db.TextEmbeddings.AllAsync(row => row.ItemId != image, token));

        Assert.Equal(image, await CaptureImageAsync(client, bearer, imageUrl, "Vault", bytes, token));
        await visionSeen.Task.WaitAsync(token);
        var visionRequest = Assert.Single(model.Requests, request => request.Path == VisionRoute);
        Assert.Equal("mock-vision", visionRequest.Payload.GetProperty("model").GetString());
        var dataUrl = visionRequest.Payload.GetProperty("messages")[0].GetProperty("content")[1]
            .GetProperty("image_url").GetProperty("url").GetString()!;
        Assert.StartsWith("data:image/jpeg;base64,", dataUrl, StringComparison.Ordinal);
        byte[] jpegHeader = [0xff, 0xd8];
        Assert.Equal(jpegHeader, Convert.FromBase64String(dataUrl[(dataUrl.IndexOf(',') + 1)..])[..2]);
        Assert.DoesNotContain("capture.invalid", visionRequest.Payload.GetRawText(), StringComparison.Ordinal);
        Assert.All(model.Requests, request => Assert.Null(request.Authorization));
        var lexical = scope.ServiceProvider.GetRequiredService<LexicalSearch>();
        Assert.Equal(image, Assert.Single(await lexical.FindAsync("pixel", token)).Id);
        Assert.Empty(await lexical.FindAsync("vermilion", token));
        var curation = scope.ServiceProvider.GetRequiredService<CurationService>();
        Assert.True(await curation.AddManualTagAsync(image, "etching", token));
        releaseVision.TrySetResult();

        var imageVector = Assert.Single(await WaitForVectorsAsync(db, [image], dimensions: 3, firstValue: 10, token));
        Assert.Equal(Assert.Single(pageVectors.Select(row => row.ModelId).Distinct()), imageVector.ModelId);
        Assert.NotEqual("shared-wire-model", imageVector.ModelId);
        Assert.Equal(new[] { Caption }, ReadInputs(model.Requests.Last().Payload));
        Assert.Equal(Caption, await db.Assets.Select(asset => asset.VlmCaption).SingleAsync(token));
        Assert.Equal(image, Assert.Single(await lexical.FindAsync("vermilion", token)).Id);
        Assert.Equal(image, Assert.Single(await lexical.FindAsync("seascape", token)).Id);
        string[] sources = ["ai", "manual"];
        Assert.Equal(sources, (await curation.GetItemAsync(image, token))!.Tags.Where(tag => tag.Name == "etching")
            .Select(tag => tag.Source).Order(StringComparer.Ordinal));
    }

    /// <summary>A restart reindexes existing text under a new identity; neither stale workers nor stale deployments can restore old vectors.</summary>
    [Fact]
    public async Task SwitchingConfiguredProviderAndDimensionFencesOldAttemptsAndReusesCaptions()
    {
        await using var database = await OwnerBootstrapTestDatabase.CreateAsync();
        using var blobs = new TestBlobDirectory();
        using var timeout = BeginTestDeadline();
        var token = timeout.Token;
        var shouldPauseOldRequests = false;
        var oldRequest = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseOld = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var wroteOldReply = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var oldModel = await MockModel.StartAsync(async (context, payload) =>
        {
            if (context.Request.Path == VisionRoute)
            {
                await ReplyVisionAsync(context);
                return;
            }
            if (Volatile.Read(ref shouldPauseOldRequests))
            {
                oldRequest.TrySetResult();
                await releaseOld.Task.WaitAsync(context.RequestAborted);
                await ReplyEmbeddingsAsync(context, payload, dimensions: 2, firstValue: 90);
                wroteOldReply.TrySetResult();
            }
            else
            {
                await ReplyEmbeddingsAsync(context, payload, dimensions: 2, firstValue: 5);
            }
        }, token);
        await using var app = CreateApp(database, blobs.Path, 1, oldModel.BaseUrl, oldModel.BaseUrl, 2);
        using var owner = new Browser(app);
        using var client = CreateReadClient(app);
        var (_, bearer) = await SignInAndPairAsync(owner);
        var image = await CaptureImageAsync(client, bearer, "https://switch.invalid/picture", "Vault", CreatePng(), token);
        var page = await CaptureWebpageAsync(client, bearer, "https://switch.invalid/page", "Vault", token);
        Guid[] itemIds = [image, page];
        await using var db = database.CreateContext();
        var oldId = Assert.Single((await WaitForVectorsAsync(db, itemIds, dimensions: 2, firstValue: 5, token)).Select(row => row.ModelId).Distinct());
        var local = new Vector(Enumerable.Repeat(0.125f, VioletDbContext.LocalSiglipVectorDimensions).ToArray());
        var asset = await db.Assets.AsNoTracking().SingleAsync(token);
        await db.Assets.ExecuteUpdateAsync(update => update.SetProperty(row => row.LocalSiglipVec, local)
            .SetProperty(row => row.OcrText, "local transcription"), token);
        await using var scope = app.Services.CreateAsyncScope();
        var curation = scope.ServiceProvider.GetRequiredService<CurationService>();
        var tag = Assert.Single((await curation.GetItemAsync(image, token))!.Tags, candidate => candidate.Name == "etching");
        Assert.True(await curation.AcceptAiTagAsync(image, tag.Id, token));

        using var visitor = new Browser(app);
        await AssertStatusAsync(HttpStatusCode.Unauthorized, visitor.PostAsync(RebuildPath, headers: ("Authorization", $"Bearer {bearer}")));
        await AssertStatusAsync(HttpStatusCode.Forbidden, owner.PostAsync(RebuildPath, origin: "https://unrelated.invalid"));
        await AssertStatusAsync(HttpStatusCode.Forbidden, owner.PostAsync(RebuildPath, origin: null));
        Volatile.Write(ref shouldPauseOldRequests, true);
        await AssertStatusAsync(HttpStatusCode.Accepted, owner.PostAsync(RebuildPath));
        await oldRequest.Task.WaitAsync(token);

        await using var newModel = await MockModel.StartAsync((context, payload) =>
            ReplyEmbeddingsAsync(context, payload, dimensions: 4, firstValue: 20), token);
        await using var next = CreateApp(database, blobs.Path, 2, oldModel.BaseUrl, newModel.BaseUrl, 4);
        using var nextOwner = new Browser(next);
        await AssertStatusAsync(HttpStatusCode.NoContent, nextOwner.PostAsync("/login", new { password = Password }));
        var current = await WaitForVectorsAsync(db, itemIds, dimensions: 4, firstValue: 20, token);
        var newId = Assert.Single(current.Select(row => row.ModelId).Distinct());
        Assert.NotEqual(oldId, newId);
        Assert.Equal(new[] { "# Catalogue of drawings", Caption }.Order(StringComparer.Ordinal), newModel.Requests
            .SelectMany(request => ReadInputs(request.Payload)).Order(StringComparer.Ordinal));
        Assert.All(newModel.Requests, request =>
        {
            Assert.Equal(EmbeddingRoute, request.Path);
            Assert.Equal("shared-wire-model", request.Payload.GetProperty("model").GetString());
        });
        Assert.Single(oldModel.Requests, request => request.Path == VisionRoute);

        await using var stale = CreateApp(database, blobs.Path, 1, oldModel.BaseUrl, oldModel.BaseUrl, 2);
        using var staleOwner = new Browser(stale);
        await AssertStatusAsync(HttpStatusCode.NoContent, staleOwner.PostAsync("/login", new { password = Password }));
        await AssertStatusAsync(HttpStatusCode.ServiceUnavailable, staleOwner.PostAsync(RebuildPath));
        var oldRequestCount = oldModel.Requests.Length;
        releaseOld.TrySetResult();
        await wroteOldReply.Task.WaitAsync(token);
        using var staleClient = CreateReadClient(stale);
        var later = await CaptureWebpageAsync(staleClient, bearer, "https://switch.invalid/after-switch", "Vault", token);
        Assert.Equal(newId, Assert.Single(await WaitForVectorsAsync(db, [later], dimensions: 4, firstValue: 20, token)).ModelId);
        Assert.Equal(oldRequestCount, oldModel.Requests.Length);
        Assert.Equal(current.Select(row => row.Id), (await ReadVectorsAsync(db, itemIds, token)).Select(row => row.Id));
        var saved = await db.Assets.AsNoTracking().SingleAsync(row => row.Id == asset.Id, token);
        Assert.Equal(Caption, saved.VlmCaption);
        Assert.Equal("local transcription", saved.OcrText);
        Assert.Equal(local.ToArray(), saved.LocalSiglipVec!.ToArray());
        var lexical = scope.ServiceProvider.GetRequiredService<LexicalSearch>();
        Assert.Equal(image, Assert.Single(await lexical.FindAsync("vermilion", token)).Id);
        Assert.Equal(new[] { page, later }.Order(), (await lexical.FindAsync("catalogue", token)).Select(hit => hit.Id).Order());
        Assert.Equal("manual", Assert.Single((await curation.GetItemAsync(image, token))!.Tags, candidate => candidate.Name == "etching").Source);
    }

    /// <summary>A passive page resave cannot expose its image or text; an explicit resave supersedes an in-flight result.</summary>
    [Fact]
    public async Task PassiveResaveCannotChangeDeepInputsButExplicitVaultResaveRefreshesThem()
    {
        await using var database = await OwnerBootstrapTestDatabase.CreateAsync();
        using var blobs = new TestBlobDirectory();
        using var timeout = BeginTestDeadline();
        var token = timeout.Token;
        var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refreshStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRefresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var model = await MockModel.StartAsync(async (context, payload) =>
        {
            if (context.Request.Path == VisionRoute)
            {
                await ReplyVisionAsync(context);
            }
            else if (ReadInputs(payload).Contains("# Original", StringComparer.Ordinal))
            {
                firstStarted.TrySetResult();
                await releaseFirst.Task.WaitAsync(context.RequestAborted);
                await ReplyEmbeddingsAsync(context, payload, dimensions: 3, firstValue: 10);
            }
            else
            {
                refreshStarted.TrySetResult();
                await releaseRefresh.Task.WaitAsync(context.RequestAborted);
                await ReplyEmbeddingsAsync(context, payload, dimensions: 3, firstValue: 20);
            }
        }, token);
        await using var app = CreateApp(database, blobs.Path, 1, model.BaseUrl, model.BaseUrl, 3);
        await using var scope = app.Services.CreateAsyncScope();
        var capture = scope.ServiceProvider.GetRequiredService<CaptureService>();
        const string url = "https://recapture.invalid/page";
        var item = (await capture.SaveWebpageAsync(new WebpageCaptureRequest("Vault", url, null, null, null, "# Original", null,
            "<!DOCTYPE html><html><body>Fixture</body></html>", null), token)).Id;
        await firstStarted.Task.WaitAsync(token);
        var primary = new PageImageInput(null, CreatePng(), "Primary", null);
        Assert.Equal(item, (await capture.SaveWebpageAsync(new WebpageCaptureRequest("Stream", url, null, null, null, "# Passive update",
            [primary], null, null), token)).Id);
        await using var db = database.CreateContext();
        var afterPassive = await db.Items.AsNoTracking().SingleAsync(token);
        Assert.Null(afterPassive.PrimaryAssetId);
        Assert.Equal("# Original", afterPassive.ReadableMarkdown);
        Assert.Equal(AssetRole.Embedded, await db.ItemAssets.Select(link => link.Role).SingleAsync(token));
        Assert.Single(model.Requests);

        Assert.Equal(item, (await capture.SaveWebpageAsync(new WebpageCaptureRequest("Vault", url, null, null, null, "# New text",
            [primary], null, null), token)).Id);
        releaseFirst.TrySetResult();
        await refreshStarted.Task.WaitAsync(token);
        Assert.Empty(await ReadVectorsAsync(db, [item], token));
        Assert.Single(model.Requests, request => request.Path == VisionRoute);
        Assert.Equal(new[] { "# New text", Caption }, ReadInputs(model.Requests.Last().Payload));
        releaseRefresh.TrySetResult();
        Assert.Equal(2, (await WaitForVectorsAsync(db, [item], dimensions: 3, firstValue: 20, token)).Length);
        Assert.Equal(1, await db.EnrichmentJobs.CountAsync(job => job.ItemId == item, token));
    }

    /// <summary>A dimension mismatch cannot commit a partial caption, assignment or vector, even after retries are exhausted.</summary>
    [Fact]
    public async Task WrongProviderDimensionExhaustsBoundedRetriesWithoutPartialOutput()
    {
        await using var database = await OwnerBootstrapTestDatabase.CreateAsync();
        using var blobs = new TestBlobDirectory();
        using var timeout = BeginTestDeadline();
        var token = timeout.Token;
        await using var model = await MockModel.StartAsync((context, payload) => context.Request.Path == VisionRoute
            ? ReplyVisionAsync(context) : ReplyEmbeddingsAsync(context, payload, dimensions: 2, firstValue: 1), token);
        await using var app = CreateApp(database, blobs.Path, 1, model.BaseUrl, model.BaseUrl, 3);
        using var owner = new Browser(app);
        using var client = CreateReadClient(app);
        var (_, bearer) = await SignInAndPairAsync(owner);
        var image = await CaptureImageAsync(client, bearer, "https://bad-dimension.invalid/image", "Vault", CreatePng(), token);
        await using var db = database.CreateContext();
        EnrichmentJob job;
        do
        {
            await Task.Delay(TimeSpan.FromMilliseconds(50), token);
            job = await db.EnrichmentJobs.AsNoTracking().SingleAsync(row => row.ItemId == image, token);
        }
        while (job.State != EnrichmentJobState.Failed);
        Assert.Equal("Enrichment attempt failed.", job.LastError);
        Assert.Equal(3, model.Requests.Count(request => request.Path == EmbeddingRoute));
        Assert.Null(await db.Assets.Select(asset => asset.VlmCaption).SingleAsync(token));
        Assert.Empty(await db.ItemTags.ToArrayAsync(token));
        Assert.Empty(await db.TextEmbeddings.ToArrayAsync(token));
    }

    /// <summary>Uses only test-owned provider endpoints and leaves Local inference unconfigured.</summary>
    private static WebApplicationFactory<Program> CreateApp(OwnerBootstrapTestDatabase database, string blobRoot, int revision,
        string vision, string embeddings, int dimensions) => Create(database, blobRoot: blobRoot).WithWebHostBuilder(builder =>
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["DeepEnrichment:Revision"] = revision.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["DeepEnrichment:Vision:BaseUrl"] = vision,
            ["DeepEnrichment:Vision:Model"] = "mock-vision",
            ["DeepEnrichment:Embeddings:BaseUrl"] = embeddings,
            ["DeepEnrichment:Embeddings:Model"] = "shared-wire-model",
            ["DeepEnrichment:Embeddings:Dimensions"] = dimensions.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["DeepEnrichment:Embeddings:SendDimensions"] = "true",
        })));

    /// <summary>Waits for committed output from the designated provider instead of assuming the worker finished.</summary>
    internal static async Task<TextEmbedding[]> WaitForVectorsAsync(VioletDbContext db, Guid[] ids, int dimensions, float firstValue,
        CancellationToken token)
    {
        while (true)
        {
            var rows = await ReadVectorsAsync(db, ids, token);
            if (rows.Count(row => row.ChunkIndex == 0 && row.Dimensions == dimensions && row.Embedding.ToArray()[0] == firstValue) == ids.Length)
            {
                return rows;
            }
            Assert.False(await db.EnrichmentJobs.AnyAsync(job => job.ItemId != null && ids.Contains(job.ItemId.Value) &&
                job.State == EnrichmentJobState.Failed, token), "Deep Enrichment failed before publishing vectors.");
            await Task.Delay(TimeSpan.FromMilliseconds(50), token);
        }
    }

    /// <summary>Reads untracked, committed vectors in deterministic item and chunk order.</summary>
    private static Task<TextEmbedding[]> ReadVectorsAsync(VioletDbContext db, Guid[] ids, CancellationToken token) =>
        db.TextEmbeddings.AsNoTracking().Where(row => ids.Contains(row.ItemId)).OrderBy(row => row.ItemId).ThenBy(row => row.ChunkIndex).ToArrayAsync(token);

    /// <summary>Bounds waits for queue polling and mock HTTP in each scenario.</summary>
    internal static CancellationTokenSource BeginTestDeadline()
    {
        var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestCancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(35));
        return timeout;
    }

    /// <summary>Returns OpenAI-style chat completion JSON with a description and two tag suggestions.</summary>
    private static Task ReplyVisionAsync(HttpContext context) => context.Response.WriteAsJsonAsync(new
    {
        choices = new[] { new { message = new { content = JsonSerializer.Serialize(new { description = Caption, tags = VisionTags }) } } },
    }, context.RequestAborted);

    /// <summary>Returns distinguishable vectors in reverse order to check that the client honors response indices.</summary>
    internal static Task ReplyEmbeddingsAsync(HttpContext context, JsonElement payload, int dimensions, float firstValue) =>
        context.Response.WriteAsJsonAsync(new
        {
            data = ReadInputs(payload).Select((_, index) => new { index, embedding = Enumerable.Repeat(firstValue + index, dimensions) }).Reverse(),
        }, context.RequestAborted);

    /// <summary>Reads the text batch sent to the mock provider.</summary>
    internal static string[] ReadInputs(JsonElement payload) => [.. payload.GetProperty("input").EnumerateArray().Select(input => input.GetString()!)];

    /// <summary>A captured mock request; fixtures never use a real provider credential.</summary>
    internal sealed record ProviderRequest(string Path, JsonElement Payload, string? Authorization);

    /// <summary>Runs real HTTP over a unique loopback port with no contact to a live AI provider.</summary>
    internal sealed class MockModel(WebApplication app, ConcurrentQueue<ProviderRequest> requests) : IAsyncDisposable
    {
        /// <summary>Loopback provider base URL ending with the OpenAI-compatible version prefix.</summary>
        internal string BaseUrl => new UriBuilder(app.Urls.Single()) { Host = "localhost", Path = "/v1/" }.Uri.AbsoluteUri;

        /// <summary>Snapshot of requests received so far.</summary>
        internal ProviderRequest[] Requests => [.. requests];

        /// <summary>Binds an ephemeral loopback endpoint and records bounded fixture requests.</summary>
        internal static async Task<MockModel> StartAsync(Func<HttpContext, JsonElement, Task> respond, CancellationToken token)
        {
            var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
            builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
            builder.Logging.ClearProviders();
            var app = builder.Build();
            var seen = new ConcurrentQueue<ProviderRequest>();
            app.MapPost(VisionRoute, RecordRequestAsync);
            app.MapPost(EmbeddingRoute, RecordRequestAsync);
            await app.StartAsync(token);
            return new MockModel(app, seen);

            async Task RecordRequestAsync(HttpContext context)
            {
                using var document = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
                var payload = document.RootElement.Clone();
                seen.Enqueue(new ProviderRequest(context.Request.Path.Value!, payload, context.Request.Headers.Authorization.FirstOrDefault()));
                await respond(context, payload);
            }
        }

        /// <inheritdoc />
        public async ValueTask DisposeAsync()
        {
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }
}
