namespace Violet.Infrastructure.Persistence.Entities;

/// <summary>Owner-managed Telegram bot credentials and pairing state.</summary>
public sealed class TelegramBotSettings
{
    /// <summary>The only primary key allowed in <c>telegram_bot_settings</c>.</summary>
    internal const int SingletonId = 1;

    /// <summary>Identifies the singleton row.</summary>
    public int Id { get; init; } = SingletonId;

    /// <summary>Increases on each save so the polling worker can detect changes.</summary>
    public long Revision { get; set; }

    /// <summary>Bot token encrypted with the Telegram Data Protection key ring.</summary>
    public byte[]? ProtectedBotToken { get; set; }

    /// <summary>Telegram's stable bot ID, which survives token rotation.</summary>
    public long? BotId { get; set; }

    /// <summary>Bot username returned by Telegram, without the leading <c>@</c>.</summary>
    public string? BotUsername { get; set; }

    /// <summary>Positive Telegram user ID of the paired owner.</summary>
    public long? OwnerUserId { get; set; }

    /// <summary>Owner's username or display name recorded at pairing time.</summary>
    public string? OwnerDisplayName { get; set; }

    /// <summary>UTC timestamp when the owner paired their Telegram account.</summary>
    public DateTimeOffset? OwnerPairedAt { get; set; }

    /// <summary>32-byte SHA-256 digest of the pending pairing code; the raw code is not stored.</summary>
    public byte[]? PairingCodeHash { get; set; }

    /// <summary>UTC timestamp when the pending pairing code expires.</summary>
    public DateTimeOffset? PairingExpiresAt { get; set; }

    /// <summary>UTC timestamp of the last settings change.</summary>
    public DateTimeOffset UpdatedAt { get; set; }
}
