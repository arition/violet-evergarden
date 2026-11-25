using System.Text.Json;

namespace Violet.Infrastructure.Persistence.Entities;

/// <summary>A named instance setting with a JSON value.</summary>
public sealed class SystemSetting
{
    /// <summary>Unique setting identifier.</summary>
    public required string Key { get; init; }

    /// <summary>JSON payload stored as <c>jsonb</c>.</summary>
    public required JsonElement Value { get; set; }
}
