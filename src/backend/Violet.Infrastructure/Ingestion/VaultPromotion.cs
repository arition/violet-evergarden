using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Violet.Infrastructure.Persistence;
using Violet.Infrastructure.Persistence.Entities;

namespace Violet.Infrastructure.Ingestion;

/// <summary>Applies a Vault transition and records missing snapshots with the caller's item write.</summary>
internal static class VaultPromotion
{
    private const string VisualSnapshotsKey = "visual_snapshots_enabled";

    /// <summary>Reads the visual snapshot opt-in; missing or non-boolean values leave it off.</summary>
    internal static async Task<bool> AreVisualSnapshotsEnabledAsync(VioletDbContext db, CancellationToken cancellationToken) =>
        (await db.SystemSettings.Where(setting => setting.Key == VisualSnapshotsKey).Select(setting => setting.Value)
            .FirstOrDefaultAsync(cancellationToken)).ValueKind == JsonValueKind.True;

    /// <summary>Requests missing snapshots only on promotion of an existing Stream webpage.</summary>
    internal static void Apply(VioletDbContext db, Item item, bool isExisting, bool areVisualSnapshotsEnabled)
    {
        if (isExisting && item.Tier == StorageTier.Stream && item.Kind == ItemKind.Webpage)
        {
            var shouldRequestHtml = item.HtmlSnapshotBlob is null;
            var shouldRequestVisual = areVisualSnapshotsEnabled && item.VisualSnapshotBlob is null;
            if (shouldRequestHtml || shouldRequestVisual)
            {
                db.VaultSnapshotRequests.Add(new VaultSnapshotRequest
                {
                    ItemId = item.Id,
                    RequestHtml = shouldRequestHtml,
                    RequestVisual = shouldRequestVisual,
                });
            }
        }
        item.Tier = StorageTier.Vault;
        item.ExpiresAt = null;
    }
}
