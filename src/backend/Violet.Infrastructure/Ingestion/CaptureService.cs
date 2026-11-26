using System.Buffers.Binary;
using System.Data;
using System.Data.Common;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Violet.Infrastructure.BlobStorage;
using Violet.Infrastructure.Curation;
using Violet.Infrastructure.Enrichment;
using Violet.Infrastructure.Imaging;
using Violet.Infrastructure.Persistence;
using Violet.Infrastructure.Persistence.Entities;
using Violet.Infrastructure.UrlCapture;

namespace Violet.Infrastructure.Ingestion;

/// <summary>Ingests webpage and image captures without fetching their sources.</summary>
public sealed class CaptureService(VioletDbContext db, CaptureMediaStore media, BlobReferenceStore references,
    EnrichmentQueue queue, LibraryEvents events, ILogger<CaptureService> logger)
{
    /// <summary>Largest encoded image a capture accepts.</summary>
    public const int MaxImageBytes = CaptureInput.MaxImageBytes;
    private const int MaxTitleChars = 4096;
    private const int MaxMarkdownChars = 1_048_576;

    /// <summary>Reports reusable image assets and known canonical URLs before transfer.</summary>
    public async Task<PreflightResult> PreflightAsync(PreflightRequest request, CancellationToken cancellationToken)
    {
        CaptureInput.ValidatePreflight(request);
        var hashes = (request.Sha256Hashes ?? []).Select(CaptureInput.RequireSha256).Distinct().ToArray();
        var urls = (request.CanonicalUrls ?? []).Select(url => CaptureInput.CanonicalizeUrl(url, "canonicalUrls") ??
            throw new CaptureRejectedException("canonicalUrls must not contain null entries.")).Distinct().ToArray();
        var knownUrls = urls.Length == 0 ? [] : (await db.Items.Where(item => urls.Contains(item.CanonicalUrl!))
            .Select(item => item.CanonicalUrl!).Distinct().ToArrayAsync(cancellationToken)).ToHashSet();
        return new PreflightResult(await media.PreflightAsync(hashes, cancellationToken),
            [.. urls.Select(url => new PreflightUrl(url, knownUrls.Contains(url)))],
            await VaultPromotion.AreVisualSnapshotsEnabledAsync(db, cancellationToken));
    }

    /// <summary>Saves a webpage or updates its existing item in place, promoting it on a Vault resave.</summary>
    public Task<CaptureResult> SaveWebpageAsync(WebpageCaptureRequest request, CancellationToken cancellationToken) =>
        SaveWebpageAsync(request, isServerCapture: false, cancellationToken);

    /// <summary>Rechecks the requirements after fetching, including any promotion request created while the fetch ran.</summary>
    internal Task<CaptureResult> SaveServerWebpageAsync(WebpageCaptureRequest request, CancellationToken cancellationToken) =>
        SaveWebpageAsync(request, isServerCapture: true, cancellationToken);

    /// <summary>Commits metadata and snapshots under the item and blob locks.</summary>
    private async Task<CaptureResult> SaveWebpageAsync(WebpageCaptureRequest request, bool isServerCapture, CancellationToken cancellationToken)
    {
        var tier = CaptureInput.ParseTier(request.Tier);
        var sourceUrl = CaptureInput.CanonicalizeUrl(request.Url, "url") ?? throw new CaptureRejectedException("url is required for a webpage.");
        var canonicalUrl = CaptureInput.CanonicalizeUrl(request.CanonicalUrl, "canonicalUrl") ?? sourceUrl;
        CaptureInput.CanonicalizeUrl(request.ReferrerUrl, "referrerUrl");
        CaptureInput.ValidateText(request.Title, "title", MaxTitleChars);
        CaptureInput.ValidateText(request.ReadableMarkdown, "readableMarkdown", MaxMarkdownChars);
        var images = CaptureInput.ParsePageImages(request.Images);
        var tags = CaptureInput.ParseManualTags(request.Tags);
        var notes = CaptureInput.NormalizeNotes(request.Notes);
        if (tier == StorageTier.Stream && (request.HtmlSnapshot is not null || request.VisualSnapshot is not null))
        {
            throw new CaptureRejectedException("Stream captures do not accept snapshots.");
        }
        if (tier == StorageTier.Stream && (tags.Length != 0 || notes is not null))
        {
            throw new CaptureRejectedException("Stream captures do not accept tags or notes.");
        }

        CaptureResult result;
        bool wasPromoted;
        string? replacedHtml = null;
        string? replacedVisual = null;
        await using (var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken))
        {
            await LockCaptureAsync(GetPageLockIdentity(canonicalUrl), cancellationToken);
            var existing = await ItemWriteLocks.FindWebpageAsync(db, canonicalUrl, cancellationToken);
            var html = request.HtmlSnapshot is { } document ? new SnapshotUpload(CaptureInput.EncodeHtml(document), BlobEncoding.ZstandardHtml) : null;
            SnapshotUpload? visual = null;
            VaultSnapshotRequest? pendingRequest = null;
            var areVisualSnapshotsEnabled = false;
            if (tier == StorageTier.Vault)
            {
                areVisualSnapshotsEnabled = await VaultPromotion.AreVisualSnapshotsEnabledAsync(db, cancellationToken);
                if (existing?.Tier == StorageTier.Vault)
                {
                    pendingRequest = await db.VaultSnapshotRequests.FindAsync([existing.Id], cancellationToken);
                }
                if (html is null && existing?.HtmlSnapshotBlob is null)
                {
                    throw new CaptureRejectedException("A Vault webpage requires an HTML snapshot.");
                }
                if (!areVisualSnapshotsEnabled && pendingRequest?.RequestVisual != true && request.VisualSnapshot is not null)
                {
                    throw new CaptureRejectedException("Visual snapshots are disabled.", isConflict: true);
                }
                if (isServerCapture && (areVisualSnapshotsEnabled || pendingRequest?.RequestVisual == true) &&
                    request.VisualSnapshot is null && !await media.HasStoredVisualAsync(existing?.VisualSnapshotBlob, cancellationToken))
                {
                    throw BareUrlCaptureService.ScreenshotUnavailable();
                }
                if (areVisualSnapshotsEnabled && existing?.VisualSnapshotBlob is null && request.VisualSnapshot is null)
                {
                    throw new CaptureRejectedException("A Vault webpage requires a visual snapshot while they are enabled.", isConflict: true);
                }
                if (request.VisualSnapshot is { } screenshot)
                {
                    try
                    {
                        visual = await CaptureMediaStore.PrepareVisualSnapshotAsync(screenshot, cancellationToken);
                    }
                    catch (CaptureRejectedException) when (isServerCapture)
                    {
                        throw BareUrlCaptureService.ScreenshotUnavailable();
                    }
                }
            }

            // Once the page exists, image captures add their own links under the same capture lock.
            var viewports = existing is null ? await FindViewportImagesAsync(canonicalUrl, cancellationToken) : [];
            var observedImages = images.Concat(viewports).ToArray();
            var assetIds = await media.AttachAsync(observedImages, html, visual, cancellationToken);
            var now = DateTimeOffset.UtcNow;
            var item = existing ?? CreateItem(ItemKind.Webpage, now);
            var previousMarkdown = item.ReadableMarkdown;
            var previousPrimary = item.PrimaryAssetId;
            var shouldUpdateMetadata = existing is null || existing.Tier == StorageTier.Stream || tier == StorageTier.Vault;
            if (shouldUpdateMetadata)
            {
                item.Url = request.Url;
                item.CanonicalUrl = canonicalUrl;
                item.Domain = new Uri(sourceUrl).IdnHost;
                item.ReferrerUrl = request.ReferrerUrl ?? item.ReferrerUrl;
                item.Title = request.Title ?? item.Title;
                item.ReadableMarkdown = request.ReadableMarkdown ?? item.ReadableMarkdown;
            }
            item.Notes = notes ?? item.Notes;
            foreach (var name in tags)
            {
                // Under the capture's item lock and transaction, so the tags commit with the capture. Other tags stay.
                await TagNames.EnsureManualAssignmentAsync(db, item.Id, await TagNames.GetOrAddAsync(db, name, cancellationToken),
                    cancellationToken);
            }

            if (html is not null && item.HtmlSnapshotBlob != html.Sha256)
            {
                replacedHtml = item.HtmlSnapshotBlob;
                item.HtmlSnapshotBlob = html.Sha256;
            }
            if (visual is not null && item.VisualSnapshotBlob != visual.Sha256)
            {
                replacedVisual = item.VisualSnapshotBlob;
                item.VisualSnapshotBlob = visual.Sha256;
            }
            wasPromoted = existing?.Tier == StorageTier.Stream && tier == StorageTier.Vault;
            await ApplyTierAsync(item, tier, existing is not null, areVisualSnapshotsEnabled, now, cancellationToken);
            if (pendingRequest is not null && (!pendingRequest.RequestHtml || item.HtmlSnapshotBlob is not null) &&
                (!pendingRequest.RequestVisual || item.VisualSnapshotBlob is not null))
            {
                db.VaultSnapshotRequests.Remove(pendingRequest);
            }

            var links = new Dictionary<(Guid AssetId, AssetRole Role), string?>();
            foreach (var image in observedImages)
            {
                var assetId = assetIds[image.Sha256];
                var role = image.Role;
                if (role == AssetRole.Primary && !shouldUpdateMetadata && item.PrimaryAssetId != assetId)
                {
                    // A passive resave can link a new image, yet must keep it ineligible for Vault vision enrichment.
                    role = AssetRole.Embedded;
                }
                var key = (assetId, role);
                if (!links.TryGetValue(key, out var linkedUrl) || linkedUrl is null)
                {
                    links[key] = image.SourceUrl;
                }
            }
            await LinkAssetsAsync(item, links, cancellationToken);
            var shouldRefreshDeep = existing is not null && tier == StorageTier.Vault &&
                (item.ReadableMarkdown != previousMarkdown || item.PrimaryAssetId != previousPrimary);
            await SaveWithEnrichmentAsync(item, [.. assetIds.Values], cancellationToken, shouldRefreshDeep);
            await transaction.CommitAsync(cancellationToken);
            result = ToResult(item);
        }

        PublishCapture(result.Id, wasPromoted);
        // A rollback could restore a replaced reference. Only ask for cleanup after disposing the committed transaction.
        foreach (var digest in new[] { replacedHtml, replacedVisual }.OfType<string>().Distinct())
        {
            try
            {
                await references.DeleteIfUnreferencedAsync(digest, cancellationToken);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or DbException or OperationCanceledException)
            {
                logger.LogWarning(exception, "Could not clean up replaced snapshot {Sha256} after capture committed.", digest);
            }
        }
        return result;
    }

    /// <summary>Saves a standalone image in its source context and links it to an already captured source page.</summary>
    public Task<CaptureResult> SaveImageAsync(ImageCaptureRequest request, CancellationToken cancellationToken) =>
        SaveImageAsync(request, expectedMimeType: null, cancellationToken);

    /// <summary>
    /// Saves an image the owner uploaded directly to Vault. It has no page or URL context, and its bytes must be a JPEG, PNG,
    /// WebP, or GIF matching the declared type.
    /// </summary>
    public Task<CaptureResult> SaveUploadedImageAsync(byte[] bytes, string mimeType, CancellationToken cancellationToken) =>
        SaveImageAsync(new ImageCaptureRequest(nameof(StorageTier.Vault), null, bytes, null, null, null, null, null), mimeType, cancellationToken);

    /// <summary>Checks an optional declared type against the detected format before any lock or write.</summary>
    private async Task<CaptureResult> SaveImageAsync(ImageCaptureRequest request, string? expectedMimeType, CancellationToken cancellationToken)
    {
        var tier = CaptureInput.ParseTier(request.Tier);
        var url = CaptureInput.CanonicalizeUrl(request.Url, "url");
        var canonicalUrl = CaptureInput.CanonicalizeUrl(request.CanonicalUrl, "canonicalUrl") ?? url;
        var sourcePageUrl = CaptureInput.CanonicalizeUrl(request.SourcePageUrl, "sourcePageUrl");
        CaptureInput.CanonicalizeUrl(request.ReferrerUrl, "referrerUrl");
        CaptureInput.ValidateText(request.Title, "title", MaxTitleChars);
        var image = CaptureInput.ParseImage(request.Sha256, request.Bytes, AssetRole.Primary, request.Url ?? request.CanonicalUrl);
        if (expectedMimeType is not null && (image.Bytes is not { } uploaded ||
            !string.Equals(ImageDerivativePipeline.DetectRasterMimeType(uploaded), expectedMimeType, StringComparison.OrdinalIgnoreCase)))
        {
            throw new CaptureRejectedException("The image must be a JPEG, PNG, WebP, or GIF matching its Content-Type.");
        }

        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        // A page and all its observations take the same capture lock, so whichever arrives second can link both.
        await LockCaptureAsync(sourcePageUrl is not null ? GetPageLockIdentity(sourcePageUrl) : $"image:{image.Sha256}:{canonicalUrl}", cancellationToken);
        var parent = sourcePageUrl is not null ? await ItemWriteLocks.FindWebpageAsync(db, sourcePageUrl, cancellationToken) : null;
        var existing = await ItemWriteLocks.FindImageAsync(db, image.Sha256, canonicalUrl, sourcePageUrl, cancellationToken);
        var assetId = (await media.AttachAsync([image], null, null, cancellationToken))[image.Sha256];
        var now = DateTimeOffset.UtcNow;
        var item = existing ?? CreateItem(ItemKind.Image, now);
        if (existing is null || existing.Tier == StorageTier.Stream || tier == StorageTier.Vault)
        {
            item.Url = image.SourceUrl ?? item.Url;
            item.CanonicalUrl = canonicalUrl;
            item.SourcePageUrl = sourcePageUrl;
            item.Domain = (sourcePageUrl ?? canonicalUrl) is { } origin ? new Uri(origin).IdnHost : null;
            item.ReferrerUrl = request.ReferrerUrl ?? item.ReferrerUrl;
            item.Title = request.Title ?? item.Title;
        }
        var wasPromoted = existing?.Tier == StorageTier.Stream && tier == StorageTier.Vault;
        await ApplyTierAsync(item, tier, existing is not null, areVisualSnapshotsEnabled: false, now, cancellationToken);
        await LinkAssetsAsync(item, new() { [(assetId, AssetRole.Primary)] = image.SourceUrl }, cancellationToken);
        if (parent is not null)
        {
            await LinkAssetsAsync(parent, new() { [(assetId, AssetRole.Viewport)] = image.SourceUrl }, cancellationToken);
        }

        await SaveWithEnrichmentAsync(item, [assetId], cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        PublishCapture(item.Id, wasPromoted);
        return ToResult(item);
    }

    /// <summary>Saves capture metadata (including generated FTS columns) and queues work in the same transaction.</summary>
    private async Task SaveWithEnrichmentAsync(Item item, Guid[] assetIds, CancellationToken cancellationToken, bool shouldRefreshDeep = false)
    {
        await db.SaveChangesAsync(cancellationToken);
        await queue.EnqueueAsync(item.Tier == StorageTier.Vault ? item.Id : null, assetIds, cancellationToken, shouldRefreshDeep);
    }

    /// <summary>Distinguishes committed promotions from other capture writes.</summary>
    private void PublishCapture(Guid itemId, bool wasPromoted)
    {
        if (wasPromoted)
        {
            events.PublishPromoted(itemId);
        }
        else
        {
            events.PublishCaptured(itemId);
        }
    }

    /// <summary>Finds observations and keeps their source items from expiring before the page links them.</summary>
    private async Task<CaptureImage[]> FindViewportImagesAsync(string canonicalUrl, CancellationToken cancellationToken)
    {
        var assets = await db.Database.SqlQuery<ViewportAsset>($"""
            SELECT a.sha256 AS "Sha256", i.url AS "Url" FROM items i JOIN assets a ON i.primary_asset_id = a.id
            WHERE i.kind = 'Image' AND i.source_page_url = {canonicalUrl}
            ORDER BY i.captured_at DESC, i.id FOR KEY SHARE OF i
            """).ToArrayAsync(cancellationToken);
        return [.. assets.Select(asset => new CaptureImage(asset.Sha256, null, AssetRole.Viewport, asset.Url))];
    }

    /// <summary>A media source observed before its parent webpage arrived.</summary>
    private sealed record ViewportAsset(string Sha256, string? Url);

    /// <summary>Serializes capture identities independently of the blob store's single-bigint lock namespace.</summary>
    private Task<int> LockCaptureAsync(string identity, CancellationToken cancellationToken)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(identity));
        var first = BinaryPrimitives.ReadInt32BigEndian(hash);
        var second = BinaryPrimitives.ReadInt32BigEndian(hash.AsSpan(sizeof(int)));
        return db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock({first}, {second})", cancellationToken);
    }

    /// <summary>Creates the common lock identity for a webpage and its image observations.</summary>
    private static string GetPageLockIdentity(string canonicalUrl) => $"page:{canonicalUrl}";

    /// <summary>Merges asset occurrences and keeps the primary link in sync with the item's primary asset.</summary>
    private async Task LinkAssetsAsync(Item item, Dictionary<(Guid AssetId, AssetRole Role), string?> links,
        CancellationToken cancellationToken)
    {
        if (links.Count == 0)
        {
            return;
        }
        var existing = db.Entry(item).State == EntityState.Added ? [] : await db.ItemAssets.Where(link => link.ItemId == item.Id)
            .ToArrayAsync(cancellationToken);
        foreach (var (key, sourceUrl) in links)
        {
            if (key.Role == AssetRole.Primary && item.PrimaryAssetId != key.AssetId)
            {
                // The filtered unique index allows one Primary. Remove the old link before inserting the replacement.
                if (existing.Any(link => link.Role == AssetRole.Primary))
                {
                    await db.ItemAssets.Where(link => link.ItemId == item.Id && link.Role == AssetRole.Primary)
                        .ExecuteDeleteAsync(cancellationToken);
                }
                item.PrimaryAssetId = key.AssetId;
            }
            var link = existing.SingleOrDefault(link => link.AssetId == key.AssetId && link.Role == key.Role);
            if (link is null)
            {
                db.ItemAssets.Add(new ItemAsset { ItemId = item.Id, AssetId = key.AssetId, Role = key.Role, SourceUrl = sourceUrl });
            }
            else if (sourceUrl is not null)
            {
                link.SourceUrl = sourceUrl;
            }
        }
    }

    /// <summary>Creates an item and tracks it as new before associating media.</summary>
    private Item CreateItem(ItemKind kind, DateTimeOffset now)
    {
        var item = new Item { Id = Guid.NewGuid(), Kind = kind, CapturedAt = now };
        db.Items.Add(item);
        return item;
    }

    /// <summary>Applies a rolling Stream TTL without allowing a passive capture to demote a Vault save.</summary>
    private async Task ApplyTierAsync(Item item, StorageTier requested, bool isExisting, bool areVisualSnapshotsEnabled,
        DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (requested == StorageTier.Vault || item.Tier == StorageTier.Vault)
        {
            VaultPromotion.Apply(db, item, isExisting, areVisualSnapshotsEnabled);
            return;
        }
        var days = CaptureSettings.ParseStreamTtlDays(await ReadSettingAsync(CaptureSettings.StreamTtlKey, cancellationToken));
        item.ExpiresAt = (item.CapturedAt > now ? item.CapturedAt : now).AddDays(days);
    }

    /// <summary>Reads only the requested setting without tracking it for writes.</summary>
    private Task<JsonElement> ReadSettingAsync(string key, CancellationToken cancellationToken) =>
        db.SystemSettings.Where(setting => setting.Key == key).Select(setting => setting.Value).FirstOrDefaultAsync(cancellationToken);

    /// <summary>Returns the saved identity and effective tier instead of the requested tier.</summary>
    private static CaptureResult ToResult(Item item) => new(item.Id, item.Tier.ToString(), item.ExpiresAt);
}
