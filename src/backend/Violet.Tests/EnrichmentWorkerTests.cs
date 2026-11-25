using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Violet.Infrastructure.Enrichment;
using Violet.Infrastructure.Persistence;
using Violet.Infrastructure.Persistence.Entities;
using Xunit;
using static Violet.Tests.OwnerAuthTestHost;
using static Violet.Tests.WorkspaceReadEndpointsTests;

namespace Violet.Tests;

/// <summary>Exercises queue durability and worker recovery with independently hosted API instances.</summary>
public sealed class EnrichmentWorkerTests
{
    /// <summary>Registered workers recover durable work and prevent an expired attempt from overwriting committed output.</summary>
    [Fact]
    public async Task ExpiredLeaseIsReclaimedAndLateOutputIsRolledBack()
    {
        await using var database = await OwnerBootstrapTestDatabase.CreateAsync();
        using var blobs = new TestBlobDirectory();
        string bearer;
        Guid capture;
        await using (var app = Create(database, blobRoot: blobs.Path))
        {
            using var owner = new Browser(app);
            using var client = CreateReadClient(app);
            (_, bearer) = await SignInAndPairAsync(owner);
            capture = await CaptureWebpageAsync(client, bearer, "https://recovery.test/abandoned", "Vault", TestCancellation);
        }

        await using var db = database.CreateContext();
        Assert.Equal(EnrichmentJobState.Pending, (await GetDeepJobAsync(db, capture, TestCancellation)).State);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestCancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var staged = new TaskCompletionSource<Guid>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var oldWorker = CreateWithHandler(database, blobs.Path, async (workerDb, targetId, token) =>
        {
            var item = await workerDb.Items.SingleAsync(item => item.Id == targetId, token);
            if (targetId == capture)
            {
                item.Notes = "stale output";
                staged.TrySetResult(targetId);
                await release.Task.WaitAsync(token);
            }
            else
            {
                item.Notes = "next output";
            }
        });
        using var captureClient = CreateReadClient(oldWorker);
        Assert.Equal(capture, await staged.Task.WaitAsync(timeout.Token));
        var abandoned = await GetDeepJobAsync(db, capture, timeout.Token);
        Assert.Equal((EnrichmentJobState.Running, 1), (abandoned.State, abandoned.AttemptCount));
        Assert.Null(await ReadNotesAsync(db, capture, timeout.Token));

        // Advance the persisted lease deadline to model a worker that outlived its lease, without a 90-second wait.
        await db.Database.ExecuteSqlAsync($"""
            UPDATE enrichment_jobs SET lease_expires_at = clock_timestamp() - interval '1 second' WHERE id = {abandoned.Id}
            """, timeout.Token);
        await using (var replacement = CreateWithHandler(database, blobs.Path, async (workerDb, targetId, token) =>
        {
            var item = await workerDb.Items.SingleAsync(item => item.Id == targetId, token);
            item.Notes = "recovered output";
        }))
        {
            using var replacementClient = CreateReadClient(replacement);
            await WaitForDeepStateAsync(db, capture, EnrichmentJobState.Completed, timeout.Token);
        }
        release.TrySetResult();
        var next = await CaptureWebpageAsync(captureClient, bearer, "https://recovery.test/next", "Vault", timeout.Token);
        await WaitForDeepStateAsync(db, next, EnrichmentJobState.Completed, timeout.Token);
        var recovered = await GetDeepJobAsync(db, capture, timeout.Token);
        Assert.Equal((EnrichmentJobState.Completed, 2), (recovered.State, recovered.AttemptCount));
        Assert.Equal("recovered output", await ReadNotesAsync(db, capture, timeout.Token));
        Assert.Equal("next output", await ReadNotesAsync(db, next, timeout.Token));
    }

    /// <summary>A failed attempt drops staged output and retries with a fresh scope.</summary>
    [Fact]
    public async Task HandlerFailureDoesNotCommitOutputAndCanBeRetried()
    {
        await using var database = await OwnerBootstrapTestDatabase.CreateAsync();
        using var blobs = new TestBlobDirectory();
        var attempts = 0;
        await using var app = CreateWithHandler(database, blobs.Path, async (db, id, token) =>
        {
            var item = await db.Items.SingleAsync(item => item.Id == id, token);
            if (Interlocked.Increment(ref attempts) == 1)
            {
                item.Notes = "discard this";
                throw new InvalidOperationException("private handler failure detail");
            }
            item.Notes = "retry succeeded";
        });
        using var owner = new Browser(app);
        using var client = CreateReadClient(app);
        var (_, bearer) = await SignInAndPairAsync(owner);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestCancellation);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var capture = await CaptureWebpageAsync(client, bearer, "https://retry.test/page", "Vault", timeout.Token);
        await using var db = database.CreateContext();
        while ((await GetDeepJobAsync(db, capture, timeout.Token)).LastError is null)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(25), timeout.Token);
        }
        Assert.Null(await ReadNotesAsync(db, capture, timeout.Token));
        var failedAttempt = await GetDeepJobAsync(db, capture, timeout.Token);
        Assert.Equal((EnrichmentJobState.Pending, 1), (failedAttempt.State, failedAttempt.AttemptCount));
        Assert.DoesNotContain("private handler failure detail", failedAttempt.LastError, StringComparison.Ordinal);
        await WaitForDeepStateAsync(db, capture, EnrichmentJobState.Completed, timeout.Token);
        Assert.Equal("retry succeeded", await ReadNotesAsync(db, capture, timeout.Token));
        Assert.Equal(2, (await GetDeepJobAsync(db, capture, timeout.Token)).AttemptCount);
    }

    /// <summary>Sharing bytes or resaving a promoted capture does not enqueue the same target twice.</summary>
    [Fact]
    public async Task CapturesQueueOncePerSharedAssetAndVaultItem()
    {
        await using var database = await OwnerBootstrapTestDatabase.CreateAsync();
        using var blobs = new TestBlobDirectory();
        await using var app = Create(database, blobRoot: blobs.Path);
        using var owner = new Browser(app);
        using var client = CreateReadClient(app);
        var (_, bearer) = await SignInAndPairAsync(owner);
        var bytes = await CreatePngAsync(TestCancellation);
        const string firstUrl = "https://dedup.test/one.png";
        var first = await CaptureImageAsync(client, bearer, firstUrl, "Stream", bytes, TestCancellation);
        var second = await CaptureImageAsync(client, bearer, "https://dedup.test/two.png", "Vault", bytes, TestCancellation);
        Assert.NotEqual(first, second);
        Assert.Equal(first, await CaptureImageAsync(client, bearer, firstUrl, "Vault", bytes, TestCancellation));
        Assert.Equal(first, await CaptureImageAsync(client, bearer, firstUrl, "Vault", bytes, TestCancellation));
        await using var db = database.CreateContext();
        var asset = await db.Assets.SingleAsync(TestCancellation);
        var jobs = await db.EnrichmentJobs.AsNoTracking().ToArrayAsync(TestCancellation);
        Assert.Equal(3, jobs.Length);
        Assert.All(jobs, job => Assert.Equal((EnrichmentJobState.Pending, 0), (job.State, job.AttemptCount)));
        Assert.Equal(asset.Id, Assert.Single(jobs, job => job.Pass == EnrichmentPass.Local).AssetId);
        Assert.Equal(new[] { first, second }.Order(), jobs.Where(job => job.Pass == EnrichmentPass.Deep).Select(job => job.ItemId!.Value).Order());
    }

    /// <summary>Starts an API instance with a real scoped Deep handler supplied by the test.</summary>
    private static WebApplicationFactory<Program> CreateWithHandler(OwnerBootstrapTestDatabase database, string blobRoot,
        Func<VioletDbContext, Guid, CancellationToken, Task> stage) => Create(database, blobRoot: blobRoot)
        .WithWebHostBuilder(builder => builder.ConfigureServices(services =>
            services.AddKeyedScoped<IEnrichmentPassHandler>(EnrichmentPass.Deep, (provider, _) =>
                new FixturePass(provider.GetRequiredService<VioletDbContext>(), stage))));

    /// <summary>Reads the committed job without reusing a tracked copy.</summary>
    private static Task<EnrichmentJob> GetDeepJobAsync(VioletDbContext db, Guid itemId, CancellationToken cancellationToken) =>
        db.EnrichmentJobs.AsNoTracking().SingleAsync(job => job.ItemId == itemId, cancellationToken);

    /// <summary>Waits for the worker's observable commit without sleeping a fixed number of seconds.</summary>
    private static async Task WaitForDeepStateAsync(VioletDbContext db, Guid itemId, EnrichmentJobState state, CancellationToken cancellationToken)
    {
        while ((await GetDeepJobAsync(db, itemId, cancellationToken)).State != state)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(25), cancellationToken);
        }
    }

    /// <summary>Uses the same scoped persistence context that the worker will commit.</summary>
    private sealed class FixturePass(VioletDbContext db, Func<VioletDbContext, Guid, CancellationToken, Task> stage) : IEnrichmentPassHandler
    {
        /// <inheritdoc />
        public Task StageOutputAsync(Guid targetId, CancellationToken cancellationToken) => stage(db, targetId, cancellationToken);
    }
}
