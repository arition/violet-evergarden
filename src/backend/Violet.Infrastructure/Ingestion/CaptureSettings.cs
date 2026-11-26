using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Violet.Infrastructure.Persistence;

namespace Violet.Infrastructure.Ingestion;

/// <summary>The owner's capture settings from <c>system_settings</c>, with defaults filled in for missing or invalid values.</summary>
/// <param name="StreamTtlDays">Days a Stream capture is kept after its latest capture, from 1 to 3,650.</param>
/// <param name="VisualSnapshotsEnabled">Whether Vault webpage saves must include a full-page screenshot.</param>
public sealed record CaptureSettings(int StreamTtlDays, bool VisualSnapshotsEnabled)
{
    /// <summary>Setting key of the Stream retention period in days.</summary>
    internal const string StreamTtlKey = "stream_ttl_days";

    /// <summary>Setting key of the Vault screenshot opt-in.</summary>
    internal const string VisualSnapshotsKey = "visual_snapshots_enabled";

    /// <summary>Retention used when no valid value is stored.</summary>
    public const int DefaultStreamTtlDays = 30;

    /// <summary>Shortest accepted Stream retention.</summary>
    public const int MinStreamTtlDays = 1;

    /// <summary>Longest accepted Stream retention, about ten years.</summary>
    public const int MaxStreamTtlDays = 3650;

    /// <summary>Reads a stored retention value, falling back to the default for anything but an in-range JSON integer.</summary>
    internal static int ParseStreamTtlDays(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var days) && days is >= MinStreamTtlDays and <= MaxStreamTtlDays
            ? days : DefaultStreamTtlDays;

    /// <summary>Treats only a stored JSON <c>true</c> as enabled.</summary>
    internal static bool ParseVisualSnapshotsEnabled(JsonElement value) => value.ValueKind == JsonValueKind.True;
}

/// <summary>Reads and replaces the owner's capture settings.</summary>
public sealed class CaptureSettingsStore(VioletDbContext db)
{
    /// <summary>Reads both settings in one query.</summary>
    public async Task<CaptureSettings> ReadAsync(CancellationToken cancellationToken)
    {
        var values = await db.SystemSettings.AsNoTracking()
            .Where(setting => setting.Key == CaptureSettings.StreamTtlKey || setting.Key == CaptureSettings.VisualSnapshotsKey)
            .ToDictionaryAsync(setting => setting.Key, setting => setting.Value, cancellationToken);
        return new CaptureSettings(CaptureSettings.ParseStreamTtlDays(values.GetValueOrDefault(CaptureSettings.StreamTtlKey)),
            CaptureSettings.ParseVisualSnapshotsEnabled(values.GetValueOrDefault(CaptureSettings.VisualSnapshotsKey)));
    }

    /// <summary>
    /// Writes both settings in one statement. A new retention applies to later Stream captures and recaptures; expiry times
    /// already set on stored items stay as they are.
    /// </summary>
    public Task SaveAsync(CaptureSettings settings, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(settings.StreamTtlDays, CaptureSettings.MinStreamTtlDays);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(settings.StreamTtlDays, CaptureSettings.MaxStreamTtlDays);
        var days = JsonSerializer.Serialize(settings.StreamTtlDays);
        var visual = JsonSerializer.Serialize(settings.VisualSnapshotsEnabled);
        return db.Database.ExecuteSqlAsync($"""
            INSERT INTO system_settings (key, value)
            VALUES ({CaptureSettings.StreamTtlKey}, {days}::jsonb), ({CaptureSettings.VisualSnapshotsKey}, {visual}::jsonb)
            ON CONFLICT (key) DO UPDATE SET value = EXCLUDED.value
            """, cancellationToken);
    }
}
