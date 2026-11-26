using System.Globalization;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Telegram.Bot.Types;
using Telegram.Bot.Types.ReplyMarkups;
using Violet.Infrastructure.Persistence;
using Violet.Infrastructure.Persistence.Entities;
using Violet.Infrastructure.Search;

namespace Violet.Api;

/// <summary>Builds private result messages and binds their inline actions to the messages Telegram actually sent.</summary>
internal sealed class TelegramItemReplies(VioletDbContext db, OwnerAuthAccess access, SignedResourceLinks links, TelegramActionState actions)
{
    private const int ResultsLimit = 5;
    private const int MaxTitleRunes = 160;
    private const int MaxWebLinkChars = 4096;

    /// <summary>Returns actions only for resources available on the saved item.</summary>
    internal async Task SendSavedItemAsync(Message message, Guid itemId, string? capturedUrl, TelegramBotTransport transport,
        CancellationToken cancellationToken)
    {
        var item = await db.Items.Where(row => row.Id == itemId)
            .Select(row => new { row.Kind, row.Tier, row.PrimaryAssetId, row.HtmlSnapshotBlob }).SingleOrDefaultAsync(cancellationToken);
        if (item is null)
        {
            await transport.ReplyAsync(message, "The item is no longer available.", null, cancellationToken);
            return;
        }
        var hit = new TelegramItemHit(itemId, item.Kind.ToString(), item.Tier.ToString(), null, capturedUrl, null, item.PrimaryAssetId);
        await SendItemAsync(message, message.From!.Id, hit, item.HtmlSnapshotBlob is not null, "Saved to Vault.", transport, cancellationToken);
    }

    /// <summary>Preserves search order and checks which of the displayed hits still have a signed HTML snapshot.</summary>
    internal async Task SendResultsAsync(Message message, long senderId, IEnumerable<TelegramItemHit> hits, string emptyText,
        TelegramBotTransport transport, CancellationToken cancellationToken)
    {
        var results = hits.Take(ResultsLimit).ToArray();
        if (results.Length == 0)
        {
            await transport.ReplyAsync(message, emptyText, null, cancellationToken);
            return;
        }
        var ids = results.Select(hit => hit.Id).ToArray();
        var currentById = await db.Items.Where(item => ids.Contains(item.Id)).Select(item => new
        {
            item.Id,
            item.Url,
            HasSnapshot = item.Kind == ItemKind.Webpage && item.Tier == StorageTier.Vault && item.HtmlSnapshotBlob != null,
        }).ToDictionaryAsync(item => item.Id, cancellationToken);
        var rank = 0;
        foreach (var hit in results)
        {
            if (!currentById.TryGetValue(hit.Id, out var item))
            {
                continue;
            }
            rank++;
            var fallback = hit.Kind == nameof(ItemKind.Image) ? DefaultTitle(ItemKind.Image) : DefaultTitle(ItemKind.Webpage);
            var title = FormatDisplayTitle(hit.Title, fallback);
            await SendItemAsync(message, senderId, hit with { OriginalUrl = item.Url ?? hit.OriginalUrl }, item.HasSnapshot,
                FormattableString.Invariant($"{rank}. {title}\n{hit.Kind} · {hit.Tier}"), transport, cancellationToken);
        }
        if (rank == 0)
        {
            await transport.ReplyAsync(message, emptyText, null, cancellationToken);
        }
    }

    /// <summary>Formats both uploaded and stored image results with the same source links and actions.</summary>
    internal Task SendSimilarResultsAsync(Message message, long senderId, ImageSearchHit[] hits,
        TelegramBotTransport transport, CancellationToken cancellationToken) => SendResultsAsync(message, senderId,
        hits.Select(hit => new TelegramItemHit(hit.Id, hit.Kind, hit.Tier, hit.Title, hit.CanonicalUrl, hit.SourcePageUrl, hit.Preview.AssetId)),
        "No similar images found.", transport, cancellationToken);

    /// <summary>Uses validated HTTP(S) destinations, scoped signed links, and opaque callbacks in separate keyboard rows.</summary>
    private async Task SendItemAsync(Message message, long senderId, TelegramItemHit hit, bool hasSnapshot, string text,
        TelegramBotTransport transport, CancellationToken cancellationToken)
    {
        List<InlineKeyboardButton> resourceButtons = [];
        var originalUrl = FormatSafeWebLink(hit.OriginalUrl);
        var sourcePageUrl = FormatSafeWebLink(hit.SourcePageUrl);
        if (originalUrl is not null)
        {
            resourceButtons.Add(InlineKeyboardButton.WithUrl("Open Original", originalUrl));
        }
        if (hit.Kind == nameof(ItemKind.Image) && sourcePageUrl is not null && sourcePageUrl != originalUrl)
        {
            resourceButtons.Add(InlineKeyboardButton.WithUrl("Source Page", sourcePageUrl));
        }
        if (hasSnapshot && CreateSignedLink(SignedResourceKind.Snapshot, hit.Id) is { } snapshotUrl)
        {
            resourceButtons.Add(InlineKeyboardButton.WithUrl("View Snapshot", snapshotUrl));
        }
        if (hit.AssetId is { } assetId && CreateSignedLink(SignedResourceKind.Media, assetId) is { } imageUrl)
        {
            resourceButtons.Add(InlineKeyboardButton.WithUrl("View Image", imageUrl));
        }
        List<(string Id, TelegramButton Button)> pending = [];
        List<InlineKeyboardButton> callbackButtons = [];
        if (hit.AssetId is { } matchedAssetId)
        {
            AddCallback("Find Similar", new(TelegramButtonKind.FindSimilar, hit.Id, matchedAssetId));
        }
        AddCallback("Add Tag", new(TelegramButtonKind.AddTag, hit.Id));
        AddCallback("Delete", new(TelegramButtonKind.Delete, hit.Id));
        var markup = new InlineKeyboardMarkup(resourceButtons.Count == 0 ? [callbackButtons] : [resourceButtons, callbackButtons]);
        var sent = await transport.ReplyAsync(message, text, markup, cancellationToken);
        if (sent.Id > 0 && sent.Chat.Id == message.Chat.Id)
        {
            foreach (var (id, button) in pending)
            {
                actions.BindButton(id, button, new(senderId, message.Chat.Id, sent.Id));
            }
        }

        void AddCallback(string label, TelegramButton button)
        {
            var id = TelegramActionState.CreateButtonId();
            pending.Add((id, button));
            callbackButtons.Add(InlineKeyboardButton.WithCallbackData(label, id));
        }
    }

    /// <summary>Rejects links with credentials, unsafe schemes, whitespace, or control characters before sending them.</summary>
    private static string? FormatSafeWebLink(string? value) => value is { Length: > 0 and <= MaxWebLinkChars } &&
        !value.Any(character => char.IsWhiteSpace(character) || char.IsControl(character)) &&
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && uri.Host.Length != 0 && uri.UserInfo.Length == 0
            ? uri.AbsoluteUri : null;

    /// <summary>Resolves a signed resource path only against the configured HTTPS owner origin.</summary>
    private string? CreateSignedLink(SignedResourceKind kind, Guid id) => access.Origin is { } origin && links.CreateUrl(kind, id) is { } path
        ? new Uri(origin, path).AbsoluteUri : null;

    /// <summary>Returns the fallback label for an item without a stored title or URL.</summary>
    internal static string DefaultTitle(ItemKind kind) => kind == ItemKind.Image ? "Saved image" : "Saved webpage";

    /// <summary>Fits untrusted titles on one line without splitting Unicode scalars or allowing direction overrides.</summary>
    internal static string FormatDisplayTitle(string? title, string fallback)
    {
        var line = new StringBuilder();
        var count = 0;
        foreach (var rune in (title ?? "").EnumerateRunes())
        {
            if (count++ == MaxTitleRunes)
            {
                break;
            }
            if (Rune.IsWhiteSpace(rune) || Rune.GetUnicodeCategory(rune) is UnicodeCategory.Control or UnicodeCategory.Format)
            {
                line.Append(' ');
            }
            else
            {
                line.Append(rune);
            }
        }
        var result = line.ToString().Trim();
        return result.Length == 0 ? fallback : result;
    }
}

/// <summary>Display fields shared by text recall, visual recall, and capture confirmation.</summary>
internal sealed record TelegramItemHit(Guid Id, string Kind, string Tier, string? Title, string? OriginalUrl, string? SourcePageUrl, Guid? AssetId);
