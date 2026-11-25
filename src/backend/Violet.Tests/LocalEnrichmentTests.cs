using System.Diagnostics.Tracing;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Violet.Infrastructure.Ingestion;
using Violet.Infrastructure.Persistence;
using Violet.Infrastructure.Persistence.Entities;
using Violet.Infrastructure.Search;
using Xunit;
using static Violet.Tests.OwnerAuthTestHost;

namespace Violet.Tests;

/// <summary>Isolates the process-wide observer for outbound HTTP requests.</summary>
[CollectionDefinition("Local model inference", DisableParallelization = true)]
public sealed class LocalModelInferenceCollection;

/// <summary>Runs the real hosted Local pass against stored image bytes and PostgreSQL search indexes.</summary>
[Collection("Local model inference")]
public sealed class LocalEnrichmentTests(ITestOutputHelper output)
{
    /// <summary>Reads text from a Stream capture and finds unlabeled images in either tier by natural language.</summary>
    [Fact]
    public async Task LocalEnrichmentIndexesRapidOcrAndRanksImagesFromSiglipTextWithoutHttp()
    {
        var models = Environment.GetEnvironmentVariable("VIOLET_TEST_LOCAL_MODELS");
        Assert.SkipUnless(!string.IsNullOrWhiteSpace(models), "Set VIOLET_TEST_LOCAL_MODELS to the verified local model directory.");
        await using var database = await OwnerBootstrapTestDatabase.CreateAsync();
        using var blobs = new TestBlobDirectory();
        using var http = new HttpRequestObserver();
        await using var app = CreateApp(database, blobs.Path, models);
        await using var scope = app.Services.CreateAsyncScope();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestCancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        var token = timeout.Token;
        var capture = scope.ServiceProvider.GetRequiredService<CaptureService>();
        var search = scope.ServiceProvider.GetRequiredService<LocalVisualSearch>();
        Assert.Empty(await search.FindAsync("a photograph", 3, token));
        var bytes = await ReadFixtureAsync("catalogue.png", token);
        var catalogue = await SaveImageAsync(capture, "Stream", "one", bytes, token);
        var page = (await capture.SaveWebpageAsync(new WebpageCaptureRequest("Stream", "https://fixtures.test/page", null, null,
            "Reference", null, [new PageImageInput(null, bytes, "Embedded", null)], null, null), token)).Id;
        var apple = await SaveImageAsync(capture, "Stream", "two", await ReadFixtureAsync("apple.png", token), token);
        var car = await SaveImageAsync(capture, "Vault", "three", await ReadFixtureAsync("car.png", token), token);

        await using var db = database.CreateContext();
        await WaitForLocalJobsAsync(db, 3, token);
        Assert.Equal(3, await db.Assets.CountAsync(token));
        var catalogueAsset = await GetPrimaryAssetAsync(db, catalogue, token);
        var actualText = await db.Assets.Where(asset => asset.Id == catalogueAsset).Select(asset => asset.OcrText).SingleAsync(token);
        output.WriteLine($"RapidOCR: {actualText}");
        Assert.Contains("CATALOGUE", actualText, StringComparison.OrdinalIgnoreCase);
        var lexical = scope.ServiceProvider.GetRequiredService<LexicalSearch>();
        var keywords = await lexical.FindAsync("summer catalogue", token);
        Assert.Equal(new[] { catalogue, page }.Order(), keywords.Select(hit => hit.Id).Order());

        Assert.Empty(await lexical.FindAsync("shiny red apple", token));
        Assert.Empty(await lexical.FindAsync("blue car", token));
        var appleAsset = await GetPrimaryAssetAsync(db, apple, token);
        var carAsset = await GetPrimaryAssetAsync(db, car, token);
        var fruit = await search.FindAsync("A shiny red apple with a green leaf.", 3, token);
        var vehicle = await search.FindAsync("A blue car with black wheels.", 3, token);
        AssertRanking(fruit, appleAsset, carAsset, "apple");
        AssertRanking(vehicle, carAsset, appleAsset, "car");
        Assert.Equal(EnrichmentJobState.Pending, await db.EnrichmentJobs.Where(job => job.ItemId == car)
            .Select(job => job.State).SingleAsync(token));
        Assert.Equal(0, http.Requests);
    }

    /// <summary>Leaves jobs unclaimed and produces neither text nor a visual vector when models cannot be used.</summary>
    [Theory]
    [InlineData("unconfigured")]
    [InlineData("missing")]
    [InlineData("incompatible")]
    public async Task UnavailableLocalEnrichmentModelsLeaveCapturePending(string modelState)
    {
        await using var database = await OwnerBootstrapTestDatabase.CreateAsync();
        using var blobs = new TestBlobDirectory();
        using var modelFiles = new TestBlobDirectory();
        if (modelState == "incompatible")
        {
            await File.WriteAllTextAsync(Path.Combine(modelFiles.Path, "tokenizer.json"), "not the pinned tokenizer", TestCancellation);
        }
        await using (var app = CreateApp(database, blobs.Path, modelState == "unconfigured" ? null : modelFiles.Path))
        {
            await using var scope = app.Services.CreateAsyncScope();
            var capture = scope.ServiceProvider.GetRequiredService<CaptureService>();
            await SaveImageAsync(capture, "Stream", "one", await ReadFixtureAsync("catalogue.png", TestCancellation), TestCancellation);
            var lexical = scope.ServiceProvider.GetRequiredService<LexicalSearch>();
            Assert.Empty(await lexical.FindAsync("summer catalogue", TestCancellation));
            var search = scope.ServiceProvider.GetRequiredService<LocalVisualSearch>();
            await Assert.ThrowsAsync<InvalidOperationException>(() => search.FindAsync("A sign", 1, TestCancellation));
        }
        await using var db = database.CreateContext();
        var job = await db.EnrichmentJobs.SingleAsync(TestCancellation);
        Assert.Equal((EnrichmentJobState.Pending, 0), (job.State, job.AttemptCount));
        var asset = await db.Assets.SingleAsync(TestCancellation);
        Assert.Null(asset.OcrText);
        Assert.Null(asset.LocalSiglipVec);
    }

    /// <summary>Starts the production service graph with local files and no external model endpoint.</summary>
    private static WebApplicationFactory<Program> CreateApp(OwnerBootstrapTestDatabase database, string root, string? models) =>
        Create(database, isSeeded: false, blobRoot: root).WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?> { ["LocalEnrichment:ModelDirectory"] = models })));

    /// <summary>Captures unlabeled image bytes without supplying searchable content in the title or URL.</summary>
    private static async Task<Guid> SaveImageAsync(CaptureService capture, string tier, string urlPart, byte[] bytes,
        CancellationToken cancellationToken) => (await capture.SaveImageAsync(new ImageCaptureRequest(tier, null, bytes,
            $"https://fixtures.test/{urlPart}", null, null, null, "Reference"), cancellationToken)).Id;

    /// <summary>Reads an original test illustration or the rendered text fixture from the test output directory.</summary>
    internal static Task<byte[]> ReadFixtureAsync(string filename, CancellationToken cancellationToken) =>
        File.ReadAllBytesAsync(Path.Combine(AppContext.BaseDirectory, "Fixtures", "LocalEnrichment", filename), cancellationToken);

    /// <summary>Polls for committed jobs in a separate context and reports any terminal failure immediately.</summary>
    internal static async Task WaitForLocalJobsAsync(VioletDbContext db, int count, CancellationToken cancellationToken)
    {
        while (true)
        {
            var jobs = await db.EnrichmentJobs.Where(job => job.Pass == EnrichmentPass.Local)
                .Select(job => job.State).ToArrayAsync(cancellationToken);
            Assert.Equal(count, jobs.Length);
            Assert.DoesNotContain(EnrichmentJobState.Failed, jobs);
            if (jobs.All(state => state == EnrichmentJobState.Completed))
            {
                return;
            }
            await Task.Delay(TimeSpan.FromMilliseconds(50), cancellationToken);
        }
    }

    /// <summary>Resolves the persisted image asset for a standalone item.</summary>
    private static Task<Guid> GetPrimaryAssetAsync(VioletDbContext db, Guid itemId, CancellationToken cancellationToken) =>
        db.Items.Where(item => item.Id == itemId).Select(item => item.PrimaryAssetId!.Value).SingleAsync(cancellationToken);

    /// <summary>Checks that the visual match outranks a distractor without assuming exact scores.</summary>
    private void AssertRanking(LocalVisualHit[] hits, Guid expectedAssetId, Guid distractorAssetId, string label)
    {
        var hitsByAssetId = hits.ToDictionary(hit => hit.AssetId);
        var top = Assert.Contains(expectedAssetId, hitsByAssetId);
        var distractor = Assert.Contains(distractorAssetId, hitsByAssetId);
        output.WriteLine($"SigLIP {label}: target cosine distance {top.Distance:F4}, distractor {distractor.Distance:F4}");
        Assert.Equal(expectedAssetId, hits[0].AssetId);
        Assert.True(top.Distance < distractor.Distance);
    }

    /// <summary>Counts managed HTTP requests during actual indexing and semantic retrieval.</summary>
    private sealed class HttpRequestObserver : EventListener
    {
        private int requests;
        internal int Requests => Volatile.Read(ref requests);

        /// <inheritdoc />
        protected override void OnEventSourceCreated(EventSource eventSource)
        {
            if (eventSource.Name == "System.Net.Http")
            {
                EnableEvents(eventSource, EventLevel.Informational);
            }
        }

        /// <inheritdoc />
        protected override void OnEventWritten(EventWrittenEventArgs eventData)
        {
            if (eventData.EventName == "RequestStart")
            {
                Interlocked.Increment(ref requests);
            }
        }
    }
}
