using Microsoft.AspNetCore.HttpLogging;
using Microsoft.AspNetCore.Mvc;
using Violet.Infrastructure.BlobStorage;
using Violet.Infrastructure.Enrichment;
using Violet.Infrastructure.Persistence;
using Violet.Infrastructure.Persistence.Entities;
using Violet.Infrastructure.Search;

namespace Violet.Api;

/// <summary>Loads Deep Enrichment settings and exposes the owner's provider settings and rebuild action.</summary>
internal static class DeepEnrichmentEndpoints
{
    private const int MaxSettingsBodyBytes = 16 * 1024;

    /// <summary>Resolves the optional content-addressed blob store when an absolute blob root is configured.</summary>
    internal static ContentAddressedBlobStore? ResolveConfiguredBlobStore(this IServiceProvider services) =>
        services.GetRequiredService<IConfiguration>()["Ingestion:BlobRoot"] is { } root && Path.IsPathFullyQualified(root)
            ? services.GetRequiredService<ContentAddressedBlobStore>() : null;

    /// <summary>
    /// Registers Deep Enrichment independently of Local inference and lexical search. Each scope sees the newest settings snapshot
    /// this process has loaded; owner-managed snapshots are refreshed in the background.
    /// </summary>
    internal static void AddDeepEnrichment(this IServiceCollection services)
    {
        services.AddSingleton<IDeepProviderKeyRing>(provider => new DeepProviderKeyRing(provider.GetRequiredService<IConfiguration>()));
        services.AddSingleton(provider => new DeepEnrichmentSettings(
            key => provider.GetRequiredService<IConfiguration>()[$"DeepEnrichment:{key}"],
            provider.GetRequiredService<IDeepProviderKeyRing>(),
            provider.GetRequiredService<ILogger<DeepEnrichmentSettings>>()));
        services.AddScoped(provider => provider.GetRequiredService<DeepEnrichmentSettings>().Current);
        services.AddHostedService<DeepEnrichmentSettingsRefresher>();
        services.AddSingleton<OpenAiDeepClient>();
        services.AddScoped<DeepEnrichmentIndex>();
        services.AddKeyedScoped<IEnrichmentPassHandler>(EnrichmentPass.Deep, (provider, _) => new DeepEnrichmentPass(
            provider.GetRequiredService<VioletDbContext>(),
            provider.ResolveConfiguredBlobStore(),
            provider.GetRequiredService<DeepEnrichmentOptions>(),
            provider.GetRequiredService<DeepEnrichmentIndex>(),
            provider.GetRequiredService<OpenAiDeepClient>()));
    }

    /// <summary>Uses the owner auth group's HTTPS, Origin, request deadline and concurrency checks. None of these routes are logged.</summary>
    internal static void MapDeepEnrichmentRoutes(this RouteGroupBuilder routes)
    {
        routes.MapPost("/deep-enrichment/rebuild", RebuildAsync).WithMetadata(new RequestSizeLimitAttribute(0))
            .WithHttpLogging(HttpLoggingFields.None);
        routes.MapGet("/deep-enrichment/settings", ReadSettingsAsync).WithHttpLogging(HttpLoggingFields.None);
        routes.MapPut("/deep-enrichment/settings", SaveSettingsAsync).WithMetadata(new RequestSizeLimitAttribute(MaxSettingsBodyBytes))
            .WithHttpLogging(HttpLoggingFields.None);
    }

    /// <summary>Accepts no request body and rebuilds only the newest active embedding model.</summary>
    private static async Task<IResult> RebuildAsync(HttpContext context, OwnerAuthStore owner, VioletDbContext db, DeepEnrichmentSettings settings)
    {
        var cancellationToken = context.RequestAborted;
        if (await owner.FindSessionAsync(context, cancellationToken) is null)
        {
            return Results.Unauthorized();
        }
        await settings.RefreshAsync(db, cancellationToken);
        return await new DeepEnrichmentIndex(db, settings.Current).RequestRebuildAsync(cancellationToken) ? Results.Accepted() :
            Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
    }

    /// <summary>Returns where provider settings come from, the configured providers without keys, and whether they run.</summary>
    private static async Task<IResult> ReadSettingsAsync(HttpContext context, OwnerAuthStore owner, VioletDbContext db,
        DeepEnrichmentSettings settings, HybridSearchOptions search)
    {
        var cancellationToken = context.RequestAborted;
        return await owner.FindSessionAsync(context, cancellationToken) is null
            ? Results.Unauthorized() : Results.Ok(await settings.DescribeAsync(db, search, cancellationToken));
    }

    /// <summary>Saves owner-managed providers. Problem details never repeat submitted values.</summary>
    private static async Task<IResult> SaveSettingsAsync(HttpContext context, OwnerAuthStore owner, VioletDbContext db,
        DeepEnrichmentSettings settings, HybridSearchOptions search)
    {
        var cancellationToken = context.RequestAborted;
        if (await owner.FindSessionAsync(context, cancellationToken) is null)
        {
            return Results.Unauthorized();
        }
        var input = await OwnerAuthEndpoints.ReadJsonAsync<DeepProviderSettingsInput>(context, MaxSettingsBodyBytes);
        try
        {
            await settings.SaveAsync(db, input, cancellationToken);
        }
        catch (DeepProviderSettingsRejectedException exception)
        {
            return Results.Problem(statusCode: exception.IsConflict ? StatusCodes.Status409Conflict : StatusCodes.Status400BadRequest,
                detail: exception.Message);
        }
        catch (DeepProviderKeyUnavailableException)
        {
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable,
                detail: "The server could not use its key storage. Try again later.");
        }
        return Results.Ok(await settings.DescribeAsync(db, search, cancellationToken));
    }
}

/// <summary>Reloads owner-managed provider settings every second so all replicas follow a save, even without traffic.</summary>
internal sealed class DeepEnrichmentSettingsRefresher(DeepEnrichmentSettings settings, IServiceScopeFactory scopes, IConfiguration configuration,
    ILogger<DeepEnrichmentSettingsRefresher> logger) : BackgroundService
{
    private static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(1);

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (settings.Management != DeepProviderManagement.Owner || string.IsNullOrWhiteSpace(configuration.GetConnectionString("Violet")))
        {
            return;
        }
        using var timer = new PeriodicTimer(RefreshInterval);
        try
        {
            do
            {
                try
                {
                    await using var scope = scopes.CreateAsyncScope();
                    await settings.RefreshAsync(scope.ServiceProvider.GetRequiredService<VioletDbContext>(), stoppingToken);
                }
                catch (Exception exception) when (!stoppingToken.IsCancellationRequested)
                {
                    logger.LogWarning("Could not refresh Deep Enrichment settings ({ErrorType}).", exception.GetType().Name);
                }
            }
            while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // The host is stopping.
        }
    }
}
