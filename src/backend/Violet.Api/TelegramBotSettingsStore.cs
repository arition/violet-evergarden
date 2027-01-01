using System.Security.Cryptography;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Violet.Infrastructure.Persistence;
using Violet.Infrastructure.Persistence.Entities;

namespace Violet.Api;

/// <summary>Runtime state of the configured Telegram bot.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<TelegramBotStatus>))]
internal enum TelegramBotStatus
{
    /// <summary>No bot token is configured.</summary>
    Off,

    /// <summary>A bot token is saved, and no Telegram owner account is paired yet.</summary>
    AwaitingPairing,

    /// <summary>The bot has usable credentials and a paired owner account.</summary>
    Running,

    /// <summary>Telegram rejected the bot token during polling.</summary>
    AuthError,

    /// <summary>Configuration conflicts, an invalid Bot API origin, or missing encryption keys prevent using the bot.</summary>
    Blocked,
}

/// <summary>Telegram bot settings returned to the owner without exposing raw tokens or pairing codes.</summary>
internal sealed record TelegramBotSettingsView(TelegramBotManagement Management, TelegramBotStatus Status, bool CanStoreBotToken,
    bool HasBotToken, string? BotUsername, bool IsPaired, string? OwnerDisplayName, DateTimeOffset? OwnerPairedAt,
    DateTimeOffset? PairingExpiresAt, bool SignedLinksEnabled);

/// <summary>
/// Combines the public settings view with decrypted polling credentials. Defined as a class so default string formatting never
/// prints <see cref="Token" />.
/// </summary>
internal sealed class TelegramBotSettingsSnapshot(TelegramBotSettingsView view, long revision, string? token, long? ownerUserId)
{
    /// <summary>Public settings for this revision.</summary>
    internal TelegramBotSettingsView View { get; } = view;

    /// <summary>Database revision, or zero for deployment settings and uninitialized storage.</summary>
    internal long Revision { get; } = revision;

    /// <summary>Decrypted bot token used only by the polling worker.</summary>
    internal string? Token { get; } = token;

    /// <summary>Telegram user ID authorized to interact with the bot.</summary>
    internal long? OwnerUserId { get; } = ownerUserId;
}

/// <summary>One-time pairing code and <c>t.me</c> deep link returned when the owner starts pairing.</summary>
internal sealed record TelegramPairingChallenge(string Code, string DeepLink, DateTimeOffset ExpiresAt);

/// <summary>Safe, fixed error returned when the server refuses a Telegram bot settings change.</summary>
internal sealed class TelegramBotSettingsRejectedException(int statusCode, string message) : Exception(message)
{
    /// <summary>HTTP status code for the rejected request.</summary>
    internal int StatusCode { get; } = statusCode;

    /// <summary>Rejects malformed or Telegram-refused input with HTTP 400.</summary>
    internal static TelegramBotSettingsRejectedException BadRequest(string message) =>
        new(StatusCodes.Status400BadRequest, message);

    /// <summary>Rejects a request that conflicts with deployment configuration or current bot state with HTTP 409.</summary>
    internal static TelegramBotSettingsRejectedException Conflict(string message) =>
        new(StatusCodes.Status409Conflict, message);

    /// <summary>Reports upstream Bot API verification failures with HTTP 503.</summary>
    internal static TelegramBotSettingsRejectedException Unavailable(string message) =>
        new(StatusCodes.Status503ServiceUnavailable, message);
}

/// <summary>Reads effective Telegram bot settings and serializes owner updates to <c>telegram_bot_settings</c>.</summary>
internal sealed class TelegramBotSettingsStore(VioletDbContext db, TelegramBotConfiguration configuration, ITelegramBotKeyRing keyRing,
    TelegramBotTokenValidator validator, SignedResourceLinks signedLinks, TimeProvider clock, TelegramBotRuntime runtime)
{
    private static readonly TimeSpan PairingChallengeLifetime = TimeSpan.FromMinutes(5);

    /// <summary>Returns the public settings view for the current revision with live polling status applied.</summary>
    internal async Task<TelegramBotSettingsView> ReadViewAsync(CancellationToken cancellationToken) =>
        runtime.ResolveView(await ReadAsync(cancellationToken));

    /// <summary>Checks whether external database writes or key-file changes require reloading the polling session.</summary>
    internal async Task<bool> NeedsReloadAsync(TelegramBotSettingsSnapshot snapshot, long activeRevision, CancellationToken cancellationToken) =>
        snapshot.View.Status == TelegramBotStatus.Blocked || (snapshot.Token is not null && !keyRing.HasStoredKeys) ||
        await db.Set<TelegramBotSettings>().Select(row => row.Revision).SingleOrDefaultAsync(cancellationToken) != activeRevision;

    /// <summary>Reads settings from the active management source. Broken deployment settings never fall back to a stored owner token.</summary>
    internal async Task<TelegramBotSettingsSnapshot> ReadAsync(CancellationToken cancellationToken)
    {
        var management = configuration.Management;
        if (management != TelegramBotManagement.Owner)
        {
            var isDeploymentReady = configuration.DeploymentToken is not null;
            var view = new TelegramBotSettingsView(
                Management: management,
                Status: isDeploymentReady ? TelegramBotStatus.Running : TelegramBotStatus.Blocked,
                CanStoreBotToken: false,
                HasBotToken: configuration.HasDeploymentToken,
                BotUsername: null,
                IsPaired: isDeploymentReady,
                OwnerDisplayName: null,
                OwnerPairedAt: null,
                PairingExpiresAt: null,
                SignedLinksEnabled: signedLinks.IsConfigured);
            return new TelegramBotSettingsSnapshot(view, revision: 0, configuration.DeploymentToken, configuration.DeploymentOwnerUserId);
        }

        var row = await db.Set<TelegramBotSettings>().AsNoTracking().SingleOrDefaultAsync(cancellationToken);
        var hasBotToken = row?.ProtectedBotToken is not null;
        var token = DecryptToken(row);
        var status = ResolveOwnerStatus(row, hasBotToken, hasReadableToken: token is not null);
        var activePairingExpiry = row?.PairingExpiresAt > clock.GetUtcNow() ? row.PairingExpiresAt : null;
        var settings = new TelegramBotSettingsView(
            Management: management,
            Status: status,
            CanStoreBotToken: configuration.HasValidApiBaseUrl && keyRing.IsAvailable,
            HasBotToken: hasBotToken,
            BotUsername: row?.BotUsername,
            IsPaired: row?.OwnerUserId is not null,
            OwnerDisplayName: row?.OwnerDisplayName,
            OwnerPairedAt: row?.OwnerPairedAt,
            PairingExpiresAt: activePairingExpiry,
            SignedLinksEnabled: signedLinks.IsConfigured);
        return new TelegramBotSettingsSnapshot(settings, row?.Revision ?? 0, token, token is null ? null : row?.OwnerUserId);
    }

    /// <summary>Validates and encrypts the token before locking the table. Preserves owner pairing only when the bot ID is unchanged.</summary>
    internal async Task SaveTokenAsync(string? token, CancellationToken cancellationToken)
    {
        RequireOwnerManagement();
        if (!keyRing.IsAvailable)
        {
            throw TelegramBotSettingsRejectedException.Conflict(
                "Ask the operator to configure TelegramBot__OwnerSettings__KeyDirectory before saving a bot token.");
        }
        var (botId, botUsername) = await validator.ValidateAsync(token, cancellationToken);
        var protectedToken = keyRing.Protect(token!);
        await UpdateAsync((row, _) =>
        {
            if (row.BotId != botId)
            {
                ClearOwnerPairing(row);
            }
            row.ProtectedBotToken = protectedToken;
            row.BotId = botId;
            row.BotUsername = botUsername;
        }, cancellationToken);
    }

    /// <summary>Clears the stored token, bot identity, owner pairing, and pending challenge even when encryption keys are unavailable.</summary>
    internal Task RemoveTokenAsync(CancellationToken cancellationToken) => UpdateAsync((row, _) =>
    {
        row.ProtectedBotToken = null;
        row.BotId = null;
        row.BotUsername = null;
        ClearOwnerPairing(row);
    }, cancellationToken);

    /// <summary>Creates a 5-minute pairing challenge that replaces any pending challenge. Stores only the SHA-256 code digest in PostgreSQL.</summary>
    internal async Task<TelegramPairingChallenge> StartPairingAsync(CancellationToken cancellationToken)
    {
        RequireOwnerManagement();
        var (code, codeHash) = AuthTokens.Create();
        TelegramPairingChallenge? challenge = null;
        await UpdateAsync((row, now) =>
        {
            if (row.OwnerUserId is not null)
            {
                throw TelegramBotSettingsRejectedException.Conflict("Unpair the current owner before pairing another account.");
            }
            if (string.IsNullOrWhiteSpace(row.BotUsername) || DecryptToken(row) is null)
            {
                throw TelegramBotSettingsRejectedException.Conflict("Save a usable bot token with a username before pairing.");
            }
            var expiresAt = now.Add(PairingChallengeLifetime);
            row.PairingCodeHash = codeHash;
            row.PairingExpiresAt = expiresAt;
            challenge = new TelegramPairingChallenge(code, $"https://t.me/{row.BotUsername}?start={code}", expiresAt);
        }, cancellationToken);
        return challenge!;
    }

    /// <summary>Clears any pending pairing challenge while keeping the paired owner intact.</summary>
    internal Task CancelPairingAsync(CancellationToken cancellationToken) =>
        UpdateAsync((row, _) => ClearPairingChallenge(row), cancellationToken);

    /// <summary>Clears the paired owner account and any pending pairing challenge while keeping the saved bot token.</summary>
    internal Task UnpairOwnerAsync(CancellationToken cancellationToken) =>
        UpdateAsync((row, _) => ClearOwnerPairing(row), cancellationToken);

    /// <summary>Atomically binds the private-chat sender when the submitted code matches an unexpired challenge in constant time.</summary>
    internal Task<bool> TryConsumePairingAsync(string? code, long userId, string? displayName, CancellationToken cancellationToken) =>
        TryConsumePairingAsync(code.AsSpan(), userId, displayName, expectedRevision: null, cancellationToken);

    /// <summary>
    /// Atomically binds the private-chat sender when the submitted code matches an unexpired challenge in constant time and the stored
    /// settings match <paramref name="expectedRevision" />.
    /// </summary>
    internal Task<bool> TryConsumePairingAsync(ReadOnlySpan<char> code, long userId, string? displayName, long? expectedRevision,
        CancellationToken cancellationToken)
    {
        if (configuration.Management != TelegramBotManagement.Owner || !configuration.HasValidApiBaseUrl ||
            !TelegramBotConfiguration.IsValidUserId(userId) || AuthTokens.Hash(code) is not { } submittedHash)
        {
            return Task.FromResult(false);
        }
        return TryUpdateAsync((row, now) =>
        {
            if (row.OwnerUserId is not null || row.PairingExpiresAt is not { } expiresAt || expiresAt <= now ||
                row.PairingCodeHash is not { } storedHash || !CryptographicOperations.FixedTimeEquals(storedHash, submittedHash) ||
                DecryptToken(row) is null)
            {
                return false;
            }
            if (expectedRevision is not null && row.Revision != expectedRevision)
            {
                // Another process changed settings. Reload before acknowledging this update so Telegram redelivers it to the new session.
                runtime.NotifyChanged();
                return false;
            }
            row.OwnerUserId = userId;
            row.OwnerDisplayName = displayName;
            row.OwnerPairedAt = now;
            ClearPairingChallenge(row);
            return true;
        }, shouldNotifyWorker: expectedRevision is null, cancellationToken);
    }

    /// <summary>Computes the owner-mode bot status from origin validity, key readability, and pairing state.</summary>
    private TelegramBotStatus ResolveOwnerStatus(TelegramBotSettings? row, bool hasBotToken, bool hasReadableToken)
    {
        if (!configuration.HasValidApiBaseUrl || (hasBotToken && !hasReadableToken))
        {
            return TelegramBotStatus.Blocked;
        }
        if (!hasBotToken)
        {
            return TelegramBotStatus.Off;
        }
        return row?.OwnerUserId is null ? TelegramBotStatus.AwaitingPairing : TelegramBotStatus.Running;
    }

    /// <summary>Applies an unconditional mutation to the locked singleton row under a new revision.</summary>
    private Task UpdateAsync(Action<TelegramBotSettings, DateTimeOffset> apply, CancellationToken cancellationToken) =>
        TryUpdateAsync((row, now) =>
        {
            apply(row, now);
            return true;
        }, shouldNotifyWorker: true, cancellationToken);

    /// <summary>
    /// Serializes writes with a table lock so even the initial singleton insert cannot race, while non-locking reads still see the
    /// last committed revision.
    /// </summary>
    private async Task<bool> TryUpdateAsync(Func<TelegramBotSettings, DateTimeOffset, bool> tryApply, bool shouldNotifyWorker,
        CancellationToken cancellationToken)
    {
        RequireOwnerManagement();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.Database.ExecuteSqlRawAsync("LOCK TABLE telegram_bot_settings IN SHARE ROW EXCLUSIVE MODE", cancellationToken);
        var row = await db.Set<TelegramBotSettings>().SingleOrDefaultAsync(cancellationToken) ?? new TelegramBotSettings();
        try
        {
            var now = clock.GetUtcNow();
            if (!tryApply(row, now))
            {
                return false;
            }
            if (row.Revision == 0)
            {
                db.Add(row);
            }
            row.Revision++;
            row.UpdatedAt = now;
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            // In-band pairing adopts the new revision directly; signaling a reload would cancel the confirmation reply and replay the batch.
            if (shouldNotifyWorker)
            {
                runtime.NotifyChanged();
            }
            return true;
        }
        finally
        {
            // Detach so subsequent reads or writes in the same DbContext scope observe external commits.
            db.Entry(row).State = EntityState.Detached;
        }
    }

    /// <summary>Returns the decrypted bot token when the Bot API origin, key ring, and stored token format are all valid.</summary>
    private string? DecryptToken(TelegramBotSettings? row)
    {
        if (!configuration.HasValidApiBaseUrl || row?.ProtectedBotToken is not { } encryptedToken)
        {
            return null;
        }
        try
        {
            var token = keyRing.Unprotect(encryptedToken);
            return TelegramBotConfiguration.IsValidTokenFormat(token) ? token : null;
        }
        catch (TelegramBotKeyUnavailableException)
        {
            return null;
        }
    }

    /// <summary>Blocks website mutations when deployment configuration controls or conflicts with Telegram settings.</summary>
    private void RequireOwnerManagement()
    {
        if (configuration.Management != TelegramBotManagement.Owner)
        {
            throw TelegramBotSettingsRejectedException.Conflict("The deployment controls Telegram bot settings.");
        }
    }

    /// <summary>Clears the paired owner account together with any pending pairing challenge.</summary>
    private static void ClearOwnerPairing(TelegramBotSettings row)
    {
        row.OwnerUserId = null;
        row.OwnerDisplayName = null;
        row.OwnerPairedAt = null;
        ClearPairingChallenge(row);
    }

    /// <summary>Clears both columns of a pairing challenge together to satisfy the table check constraint.</summary>
    private static void ClearPairingChallenge(TelegramBotSettings row)
    {
        row.PairingCodeHash = null;
        row.PairingExpiresAt = null;
    }
}
