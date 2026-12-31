using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Violet.Infrastructure.Ingestion;
using Violet.Infrastructure.Persistence;
using Violet.Infrastructure.Persistence.Entities;

namespace Violet.Infrastructure.UrlCapture;

/// <summary>Raised before a URL capture commits if policy, origin, or renderer availability prevents it.</summary>
public sealed class UrlCaptureException(UrlCaptureFailure failure, string message) : Exception(message)
{
    /// <summary>Identifies the failed boundary without exposing origin or renderer details.</summary>
    public UrlCaptureFailure Failure { get; } = failure;
}

/// <summary>Distinguishes input policy from origin failures and temporary capture unavailability.</summary>
public enum UrlCaptureFailure
{
    Rejected,
    Upstream,
    Unavailable,
}

/// <summary>Registers the reusable URL capture workflow and its process-wide resource limits.</summary>
public static class BareUrlCaptureRegistration
{
    /// <summary>Uses separate transports for public origins and the optional trusted internal renderer.</summary>
    public static IServiceCollection AddBareUrlCapture(this IServiceCollection services, string? rendererBaseUrl)
    {
        services.AddSingleton(_ => PublicHttpFetcher.Create());
        services.AddSingleton(_ => new RendererClient(rendererBaseUrl));
        services.AddScoped(provider => new BareUrlCaptureService(provider.GetRequiredService<VioletDbContext>(),
            provider.GetRequiredService<CaptureService>(), provider.GetRequiredService<CaptureMediaStore>(),
            provider.GetRequiredService<PublicHttpFetcher>(), provider.GetRequiredService<RendererClient>()));
        return services;
    }
}

/// <summary>Saves a bare URL to Vault through the same storage and snapshot gates as client captures.</summary>
public sealed class BareUrlCaptureService
{
    private static readonly SemaphoreSlim CaptureSlots = new(2, 2);
    private readonly VioletDbContext db;
    private readonly CaptureService captures;
    private readonly CaptureMediaStore media;
    private readonly PublicHttpFetcher fetcher;
    private readonly RendererClient renderer;

    /// <summary>Shares transports across requests without sharing database state.</summary>
    internal BareUrlCaptureService(VioletDbContext db, CaptureService captures, CaptureMediaStore media,
        PublicHttpFetcher fetcher, RendererClient renderer) =>
        (this.db, this.captures, this.media, this.fetcher, this.renderer) = (db, captures, media, fetcher, renderer);

    /// <summary>Attempts rendering first, falling back to HTTP extraction when no missing screenshot is required.</summary>
    public async Task<CaptureResult> SaveAsync(string? rawUrl, CancellationToken cancellationToken, Guid? captureId = null)
    {
        var url = PublicHttpFetcher.RequirePublicUrl(rawUrl);
        if (!await CaptureSlots.WaitAsync(0, cancellationToken))
        {
            throw new UrlCaptureException(UrlCaptureFailure.Unavailable, "URL capture is busy. Try again shortly.");
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(28));
        try
        {
            var captureToken = deadline.Token;
            var target = await db.Items.Where(item => item.Kind == ItemKind.Webpage && item.CanonicalUrl == url.AbsoluteUri)
                .Select(item => new { item.VisualSnapshotBlob, WantsVisual = db.VaultSnapshotRequests.Any(request => request.ItemId == item.Id && request.RequestVisual) })
                .SingleOrDefaultAsync(captureToken);
            var isVisualRequired = (target?.WantsVisual == true || await VaultPromotion.AreVisualSnapshotsEnabledAsync(db, captureToken)) &&
                !await media.HasStoredVisualAsync(target?.VisualSnapshotBlob, captureToken);
            var rendered = await renderer.TryRenderAsync(url, isVisualRequired, captureToken);
            if (isVisualRequired && rendered is null)
            {
                throw ScreenshotUnavailable();
            }
            var page = rendered?.Document ?? await fetcher.GetAsync(url, PublicHttpFetcher.MaxDocumentBytes, captureToken);
            var archive = await PageArchive.CreateAsync(page, fetcher, captureToken);
            return await captures.SaveServerWebpageAsync(new WebpageCaptureRequest(nameof(StorageTier.Vault), url.AbsoluteUri,
                null, null, archive.Title, archive.ReadableText, null, archive.Html, rendered?.VisualSnapshot, CaptureId: captureId), captureToken);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new UrlCaptureException(UrlCaptureFailure.Unavailable, "URL capture exceeded its time limit. Try again later.");
        }
        finally
        {
            CaptureSlots.Release();
        }
    }

    /// <summary>Reports an unmet screenshot requirement without promising a partial capture.</summary>
    internal static UrlCaptureException ScreenshotUnavailable() =>
        new(UrlCaptureFailure.Unavailable, "A visual snapshot is required but the renderer could not provide one. Try again when it is available.");
}
