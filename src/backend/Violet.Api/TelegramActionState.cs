using System.Security.Cryptography;

namespace Violet.Api;

/// <summary>Keeps short-lived button and prompt state for the bot's sequential update loop.</summary>
internal sealed class TelegramActionState(TimeProvider clock)
{
    private const int ButtonIdBytes = 16;
    private const int ButtonIdHexChars = ButtonIdBytes * 2;
    private const int MaxPending = 256;
    private static readonly TimeSpan ResultButtonLifetime = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan PromptLifetime = TimeSpan.FromMinutes(5);
    private readonly Dictionary<string, PendingAction<TelegramButton>> buttons = [];
    private readonly Dictionary<(long ChatId, int MessageId), PendingAction<TelegramTagPrompt>> tagPrompts = [];

    /// <summary>Creates an opaque Bot API callback key without embedding a library identifier.</summary>
    internal static string CreateButtonId() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(ButtonIdBytes));

    /// <summary>Binds a button to the exact message returned by Telegram after sending it.</summary>
    internal void BindButton(string id, TelegramButton button, TelegramActionScope scope) =>
        Remember(buttons, id, button, scope, button.Kind == TelegramButtonKind.ConfirmDelete ? PromptLifetime : ResultButtonLifetime);

    /// <summary>Rejects unknown, expired, and out-of-scope callbacks.</summary>
    internal TelegramButton? FindButton(string? id, TelegramActionScope scope) =>
        id is { Length: ButtonIdHexChars } ? Find(buttons, id, scope)?.Target : null;

    /// <summary>Consumes a mutation button after it successfully sends a prompt or commits a deletion.</summary>
    internal void RemoveButton(string id) => buttons.Remove(id);

    /// <summary>Allows a tag only in a reply to this specific prompt.</summary>
    internal void BindTagPrompt(Guid itemId, TelegramActionScope scope) =>
        Remember(tagPrompts, (scope.ChatId, scope.MessageId), new TelegramTagPrompt(itemId), scope, PromptLifetime);

    /// <summary>Resolves a reply to an active prompt, checking its original sender and chat.</summary>
    internal TelegramTagPrompt? FindTagPrompt(TelegramActionScope scope) => Find(tagPrompts, (scope.ChatId, scope.MessageId), scope)?.Target;

    /// <summary>Consumes a prompt after the tag transaction finishes.</summary>
    internal void RemoveTagPrompt(TelegramActionScope scope) => tagPrompts.Remove((scope.ChatId, scope.MessageId));

    /// <summary>Bounds storage even if the owner repeatedly opens searches without acting on the results.</summary>
    private void Remember<TKey, T>(Dictionary<TKey, PendingAction<T>> entries, TKey key, T target, TelegramActionScope scope, TimeSpan lifetime)
        where TKey : notnull
    {
        var now = clock.GetTimestamp();
        List<TKey>? expiredKeys = null;
        foreach (var (existingKey, existing) in entries)
        {
            if (clock.GetElapsedTime(existing.IssuedAt, now) >= existing.Lifetime)
            {
                (expiredKeys ??= []).Add(existingKey);
            }
        }
        if (expiredKeys is not null)
        {
            foreach (var expiredKey in expiredKeys)
            {
                entries.Remove(expiredKey);
            }
        }
        if (entries.Count >= MaxPending && !entries.ContainsKey(key))
        {
            entries.Remove(entries.MinBy(pair => pair.Value.IssuedAt).Key);
        }
        entries[key] = new(target, scope, now, lifetime);
    }

    /// <summary>Measures expiry on the process clock so wall-clock changes cannot extend an action.</summary>
    private PendingAction<T>? Find<TKey, T>(Dictionary<TKey, PendingAction<T>> entries, TKey key, TelegramActionScope scope) where TKey : notnull =>
        entries.TryGetValue(key, out var entry) && entry.Scope == scope && clock.GetElapsedTime(entry.IssuedAt) < entry.Lifetime
            ? entry : null;

    /// <summary>A target and the message scope in which it may be used.</summary>
    private sealed record PendingAction<T>(T Target, TelegramActionScope Scope, long IssuedAt, TimeSpan Lifetime);
}

/// <summary>The authorized actor and exact Bot API message that carries an action.</summary>
internal readonly record struct TelegramActionScope(long SenderId, long ChatId, int MessageId);

/// <summary>A callback's target item and optional matched image.</summary>
internal sealed record TelegramButton(TelegramButtonKind Kind, Guid ItemId, Guid? AssetId = null);

/// <summary>A tag prompt can retry only the same normalized tag if the database outcome is uncertain.</summary>
internal sealed class TelegramTagPrompt(Guid itemId)
{
    private string? attemptedTag;
    internal Guid ItemId { get; } = itemId;

    /// <summary>Reserves the first valid name before starting any database work.</summary>
    internal bool CanApply(string name) => (attemptedTag ??= name) == name;
}

/// <summary>Actions dispatched by the bot rather than opened as URL buttons.</summary>
internal enum TelegramButtonKind
{
    /// <summary>Runs visual similarity search from the result's matched image.</summary>
    FindSimilar,

    /// <summary>Sends a single-use reply prompt that adds one manual tag.</summary>
    AddTag,

    /// <summary>Sends a single-use confirmation button before deleting an item.</summary>
    Delete,

    /// <summary>Permanently deletes the prompted item and cleans up unshared files.</summary>
    ConfirmDelete,
}
