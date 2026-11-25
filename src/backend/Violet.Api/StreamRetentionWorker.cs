using Violet.Infrastructure.Retention;

namespace Violet.Api;

/// <summary>Runs one retention batch at a time with a fresh database scope.</summary>
internal sealed class StreamRetentionWorker(IServiceScopeFactory scopes, IConfiguration configuration,
    ILogger<StreamRetentionWorker> logger) : BackgroundService
{
    private static readonly TimeSpan SweepInterval = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan BacklogInterval = TimeSpan.FromSeconds(1);

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!configuration.GetValue("Retention:Enabled", true) ||
            string.IsNullOrWhiteSpace(configuration.GetConnectionString("Violet")) ||
            configuration["Ingestion:BlobRoot"] is not { } blobRoot || !Path.IsPathFullyQualified(blobRoot))
        {
            return;
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            var delay = SweepInterval;
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var reaper = scope.ServiceProvider.GetRequiredService<StreamRetentionReaper>();
                if (await reaper.ReapBatchAsync(DateTimeOffset.UtcNow, stoppingToken) == StreamRetentionReaper.BatchSize)
                {
                    delay = BacklogInterval;
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception exception)
            {
                logger.LogError(exception, "Stream retention sweep failed. The worker will retry on its next pass.");
            }
            try
            {
                await Task.Delay(delay, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }
}
