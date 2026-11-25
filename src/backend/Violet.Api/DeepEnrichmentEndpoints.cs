using Microsoft.AspNetCore.HttpLogging;
using Microsoft.AspNetCore.Mvc;
using Violet.Infrastructure.BlobStorage;
using Violet.Infrastructure.Enrichment;
using Violet.Infrastructure.Persistence;
using Violet.Infrastructure.Persistence.Entities;

namespace Violet.Api;

/// <summary>Loads operator-only Deep Enrichment settings and exposes a protected rebuild action.</summary>
internal static class DeepEnrichmentEndpoints
{
    /// <summary>Resolves the optional content-addressed blob store when an absolute blob root is configured.</summary>
    internal static ContentAddressedBlobStore? ResolveConfiguredBlobStore(this IServiceProvider services) =>
        services.GetRequiredService<IConfiguration>()["Ingestion:BlobRoot"] is { } root && Path.IsPathFullyQualified(root)
            ? services.GetRequiredService<ContentAddressedBlobStore>() : null;

    /// <summary>Registers Deep Enrichment independently of Local inference and lexical search.</summary>
    internal static void AddDeepEnrichment(this IServiceCollection services)
    {
        services.AddSingleton<DeepEnrichmentOptions>(ReadOptions);
        services.AddSingleton<OpenAiDeepClient>();
        services.AddScoped<DeepEnrichmentIndex>();
        services.AddKeyedScoped<IEnrichmentPassHandler>(EnrichmentPass.Deep, (provider, _) => new DeepEnrichmentPass(
            provider.GetRequiredService<VioletDbContext>(),
            provider.ResolveConfiguredBlobStore(),
            provider.GetRequiredService<DeepEnrichmentOptions>(),
            provider.GetRequiredService<DeepEnrichmentIndex>(),
            provider.GetRequiredService<OpenAiDeepClient>()));
    }

    /// <summary>Keeps invalid Deep settings from enabling egress or stopping capture, FTS, and Local inference.</summary>
    private static DeepEnrichmentOptions ReadOptions(IServiceProvider services)
    {
        var configuration = services.GetRequiredService<IConfiguration>();
        try
        {
            return new DeepEnrichmentOptions(key => configuration[$"DeepEnrichment:{key}"]);
        }
        catch (InvalidOperationException exception)
        {
            services.GetRequiredService<ILogger<EnrichmentWorker>>().LogWarning("Deep Enrichment is disabled: {Reason}", exception.Message);
            return new DeepEnrichmentOptions(_ => null);
        }
    }

    /// <summary>Uses the owner auth group's HTTPS, Origin, request deadline and concurrency checks.</summary>
    internal static void MapDeepEnrichmentRebuild(this RouteGroupBuilder routes) =>
        routes.MapPost("/deep-enrichment/rebuild", RebuildAsync).WithMetadata(new RequestSizeLimitAttribute(0))
            .WithHttpLogging(HttpLoggingFields.None);

    /// <summary>Accepts no request body and rebuilds only the configured active model.</summary>
    private static async Task<IResult> RebuildAsync(HttpContext context, OwnerAuthStore owner, DeepEnrichmentIndex index)
    {
        if (await owner.FindSessionAsync(context, context.RequestAborted) is null)
        {
            return Results.Unauthorized();
        }
        return await index.RequestRebuildAsync(context.RequestAborted) ? Results.Accepted() :
            Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
    }
}
