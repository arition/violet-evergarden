using System.Threading.Channels;
using Violet.Infrastructure.Enrichment;
using Violet.Infrastructure.Persistence.Entities;

namespace Violet.Api;

/// <summary>Dispatches one job per registered pass at a time without making capture wait on a channel.</summary>
internal sealed class EnrichmentWorker(IServiceScopeFactory scopes, IServiceProviderIsKeyedService registrations,
    LibraryEvents events, ILogger<EnrichmentWorker> logger) : BackgroundService
{
    private const int ChannelCapacity = 16;
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan AttemptDeadline = TimeSpan.FromSeconds(60);

    /// <inheritdoc />
    protected override Task ExecuteAsync(CancellationToken stoppingToken) => Task.WhenAll(Enum.GetValues<EnrichmentPass>()
        .Where(pass => registrations.IsKeyedService(typeof(IEnrichmentPassHandler), pass))
        .Select(pass => RunPassAsync(pass, stoppingToken)));

    /// <summary>Runs a separate bounded dispatch channel for each enabled pass.</summary>
    private async Task RunPassAsync(EnrichmentPass pass, CancellationToken stoppingToken)
    {
        await using (var scope = scopes.CreateAsyncScope())
        {
            if (!scope.ServiceProvider.GetRequiredKeyedService<IEnrichmentPassHandler>(pass).IsReady())
            {
                return;
            }
        }

        var channel = Channel.CreateBounded<Guid>(new BoundedChannelOptions(ChannelCapacity)
        {
            SingleReader = true,
            SingleWriter = true,
        });
        try
        {
            await Task.WhenAll(DispatchAsync(pass, channel.Writer, stoppingToken), ConsumeAsync(pass, channel.Reader, stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Unclaimed IDs remain in PostgreSQL; abandoned attempts become claimable again after their leases expire.
        }
    }

    /// <summary>Polls committed job IDs only when the worker can accept more.</summary>
    private async Task DispatchAsync(EnrichmentPass pass, ChannelWriter<Guid> writer, CancellationToken stoppingToken)
    {
        var isReconciled = false;
        try
        {
            while (await writer.WaitToWriteAsync(stoppingToken))
            {
                try
                {
                    Guid[] jobIds;
                    await using (var scope = scopes.CreateAsyncScope())
                    {
                        var services = scope.ServiceProvider;
                        var handler = services.GetRequiredKeyedService<IEnrichmentPassHandler>(pass);
                        if (!isReconciled)
                        {
                            await handler.ReconcileAsync(stoppingToken);
                            isReconciled = true;
                        }
                        var generation = await handler.GetClaimGenerationAsync(stoppingToken);
                        jobIds = !handler.CanClaim(generation) ? [] : await services.GetRequiredService<EnrichmentQueue>()
                            .FindReadyAsync(pass, ChannelCapacity, stoppingToken, generation);
                    }
                    foreach (var jobId in jobIds)
                    {
                        await writer.WriteAsync(jobId, stoppingToken);
                    }
                }
                catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogWarning("Could not poll the {Pass} enrichment queue ({ErrorType}).", pass, exception.GetType().Name);
                }
                await Task.Delay(PollInterval, stoppingToken);
            }
        }
        finally
        {
            writer.TryComplete();
        }
    }

    /// <summary>Claims just before execution. Skips stale hints and leaves other jobs available on failure.</summary>
    private async Task ConsumeAsync(EnrichmentPass pass, ChannelReader<Guid> reader, CancellationToken stoppingToken)
    {
        await foreach (var jobId in reader.ReadAllAsync(stoppingToken))
        {
            stoppingToken.ThrowIfCancellationRequested();
            try
            {
                await RunJobAsync(pass, jobId, stoppingToken);
            }
            catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
            {
                logger.LogWarning("Could not update enrichment job {JobId} ({ErrorType}).", jobId, exception.GetType().Name);
            }
        }
    }

    /// <summary>Stages output in a fresh scope and publishes only after the fenced commit succeeds.</summary>
    private async Task RunJobAsync(EnrichmentPass pass, Guid jobId, CancellationToken stoppingToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var queue = services.GetRequiredService<EnrichmentQueue>();
        var handler = services.GetRequiredKeyedService<IEnrichmentPassHandler>(pass);
        var generation = await handler.GetClaimGenerationAsync(stoppingToken);
        if (!handler.CanClaim(generation) || await queue.TryClaimAsync(pass, jobId, stoppingToken, generation) is not { } claim)
        {
            return;
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        deadline.CancelAfter(AttemptDeadline);
        try
        {
            await handler.StageOutputAsync(claim.TargetId, generation, deadline.Token);
            deadline.Token.ThrowIfCancellationRequested();
            if (await queue.CompleteAsync(claim, deadline.Token, token => handler.PersistOutputAsync(generation, token)))
            {
                events.PublishEnriched(pass, claim.TargetId);
            }
        }
        catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
        {
            logger.LogWarning("Enrichment job {JobId} attempt {Attempt} failed ({ErrorType}).",
                jobId, claim.AttemptCount, exception.GetType().Name);
            await queue.RecordFailureAsync(claim, stoppingToken);
        }
    }
}
