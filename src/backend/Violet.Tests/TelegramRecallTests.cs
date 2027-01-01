using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Pgvector;
using Violet.Api;
using Violet.Infrastructure.BlobStorage;
using Violet.Infrastructure.Curation;
using Violet.Infrastructure.Enrichment;
using Violet.Infrastructure.Ingestion;
using Violet.Infrastructure.Persistence;
using Violet.Infrastructure.Persistence.Entities;
using Violet.Infrastructure.UrlCapture;
using Xunit;
using static Violet.Tests.OwnerAuthTestHost;
using static Violet.Tests.TelegramCaptureTests;

namespace Violet.Tests;

/// <summary>Exercises Telegram recall and curation through the hosted poller, PostgreSQL, and the real blob store.</summary>
public sealed class TelegramRecallTests
{
    private const string PageUrl = "https://publication.test/orchard";
    private const string ImageUrl = "https://images.test/orchard.png";
    private const string StaleAction = "This action is no longer available.";

    /// <summary>Only the owner gets the plain-text guide, including when Telegram appends a valid bot username.</summary>
    [Fact]
    public async Task HelpAndStartShowCaptureAndSearchGuideOnlyInOwnerChat()
    {
        using var telegram = new TelegramFixture();
        using var origin = new UrlCaptureFixture(_ => throw new InvalidOperationException("Help must not fetch links."));
        await using var database = await OwnerBootstrapTestDatabase.CreateAsync();
        using var storage = new TestBlobDirectory();
        await using var app = CreateApp(database, storage, telegram, origin, signingKey: null);
        app.StartServer();

        await telegram.SendAsync(
            Message(1, new { text = "/help" }),
            Message(2, new { text = "/start" }),
            Message(3, new { text = "/help@example_bot" }),
            Message(4, new { text = "/start@example_bot https://publication.test/ignored" }),
            Message(5, new { text = "/help@invalid-bot https://publication.test/ignored" }),
            Message(6, new { text = "/help" }, OtherId, OtherId),
            Message(7, new { text = "/start" }, chatType: "group"));

        Assert.Equal([1, 2, 3, 4], telegram.Replies.Select(ReplyTo));
        Assert.All(telegram.Sent, reply =>
        {
            Assert.Contains("Vault", reply.Text);
            Assert.Contains("URLs", reply.Text);
            Assert.Contains("photos", reply.Text);
            Assert.Contains("uncompressed image files", reply.Text);
            Assert.Contains("forward", reply.Text);
            Assert.Contains("/search <query>", reply.Text);
            Assert.Contains("/similar", reply.Text);
            Assert.Contains("/help", reply.Text);
            Assert.DoesNotContain("Paired with Violet", reply.Text);
            Assert.DoesNotContain("\r", reply.Text);
            Assert.False(reply.Body.TryGetProperty("parse_mode", out _));
            Assert.False(reply.Body.TryGetProperty("reply_markup", out _));
            Assert.True(reply.Body.GetProperty("link_preview_options").GetProperty("is_disabled").GetBoolean());
        });
    }

    /// <summary>Search returns stored pages and images, with plain titles, signed links, and the matching actions.</summary>
    [Fact]
    public async Task SearchRecallsPageAndImageWithSignedResources()
    {
        const string snapshot = "<html><body><p>Quince trees in the orchard.</p></body></html>";
        var bytes = CreateRaster(isJpeg: false);
        await using var model = await DeepEnrichmentTests.MockModel.StartAsync((_, _) =>
            throw new InvalidOperationException("Default recall must not send queries to external providers."), TestCancellation);
        var providerUrl = new UriBuilder(model.BaseUrl) { Host = "127.0.0.1" }.Uri.AbsoluteUri;
        using var telegram = new TelegramFixture();
        using var origin = new UrlCaptureFixture(_ => throw new InvalidOperationException("Recall must not fetch source links."));
        await using var database = await OwnerBootstrapTestDatabase.CreateAsync();
        using var storage = new TestBlobDirectory();
        await using var app = CreateApp(database, storage, telegram, origin, SigningKey).WithWebHostBuilder(builder => builder
            .ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["DeepEnrichment:Revision"] = "1",
                ["DeepEnrichment:Embeddings:BaseUrl"] = providerUrl,
                ["DeepEnrichment:Embeddings:AllowPrivateHttp"] = "true",
                ["DeepEnrichment:Embeddings:Model"] = "synthetic-embed",
                ["DeepEnrichment:Embeddings:Dimensions"] = "2",
                ["HybridSearch:AllowExternalQueryEmbeddings"] = null,
            })));
        using var client = CreateReadClient(app);
        await using var scope = app.Services.CreateAsyncScope();
        var capture = scope.ServiceProvider.GetRequiredService<CaptureService>();
        var page = await capture.SaveWebpageAsync(new("Vault", PageUrl, null, null, "Quince <b>orchard</b>\u202e\nnotes", "Quince trees in the orchard.",
            null, snapshot, null), TestCancellation);
        var image = await capture.SaveImageAsync(new("Vault", null, bytes, ImageUrl, null, PageUrl, null, "Quince illustration"), TestCancellation);
        await using var db = database.CreateContext();
        var imageAsset = await db.Items.Where(item => item.Id == image.Id).Select(item => item.PrimaryAssetId).SingleAsync(TestCancellation);
        var snapshotDigest = await db.Items.Where(item => item.Id == page.Id).Select(item => item.HtmlSnapshotBlob).SingleAsync(TestCancellation);
        Assert.NotNull(snapshotDigest);
        var blobs = scope.ServiceProvider.GetRequiredService<ContentAddressedBlobStore>();
        await blobs.VerifyAsync(snapshotDigest, BlobEncoding.ZstandardHtml, TestCancellation);
        await scope.ServiceProvider.GetRequiredService<DeepEnrichmentIndex>().ReconcileAsync(TestCancellation);
        var modelId = scope.ServiceProvider.GetRequiredService<DeepEnrichmentOptions>().EmbeddingModelId!;
        db.TextEmbeddings.Add(new TextEmbedding
        {
            Id = Guid.NewGuid(),
            ItemId = page.Id,
            ModelId = modelId,
            ChunkIndex = 0,
            Dimensions = 2,
            Embedding = new Vector(new float[] { 1f, 0f }),
        });
        await db.SaveChangesAsync(TestCancellation);

        await telegram.SendAsync(Message(1, new { text = "/search quince" }),
            Message(2, new { text = "/search quince" }, OtherId),
            Message(3, new { text = "/search quince" }, chatType: "group"),
            Message(4, new { text = "/search " + new string('q', 513) }),
            Message(5, new { text = "/search@example_bot absentword" }));
        Assert.Equal([1, 1, 4, 5], telegram.Replies.Select(ReplyTo));
        var pageResult = Assert.Single(telegram.Sent, reply => reply.Text.Contains("Quince <b>orchard</b>  notes", StringComparison.Ordinal));
        var imageResult = Assert.Single(telegram.Sent, reply => reply.Text.Contains("Quince illustration", StringComparison.Ordinal));
        Assert.All(telegram.Replies, reply =>
        {
            Assert.False(reply.TryGetProperty("parse_mode", out _));
            Assert.True(reply.GetProperty("link_preview_options").GetProperty("is_disabled").GetBoolean());
        });
        Assert.Equal("No matching items.", telegram.Sent.Last().Text);
        var pageLinks = Buttons(pageResult.Body, "url");
        Assert.Equal(PageUrl, pageLinks["Open Original"]);
        using (var response = await ReadSignedAsync(client, pageLinks["View Snapshot"], $"/api/snapshots/{page.Id:D}/raw", "text/html"))
        {
            Assert.Equal(snapshot, await response.Content.ReadAsStringAsync(TestCancellation));
        }
        var imageLinks = Buttons(imageResult.Body, "url");
        Assert.Equal(ImageUrl, imageLinks["Open Original"]);
        Assert.Equal(PageUrl, imageLinks["Source Page"]);
        using var preview = await ReadSignedAsync(client, imageLinks["View Image"], $"/api/media/{imageAsset:D}/raw", "image/png");
        Assert.Equal(bytes, await preview.Content.ReadAsByteArrayAsync(TestCancellation));
        Assert.Contains("Find Similar", Buttons(imageResult.Body, "callback_data").Keys);
        Assert.Empty(telegram.FileIds);

        await telegram.SendAsync(Callback(6, pageResult, "Delete"));
        var prompt = telegram.Sent.Last();
        Assert.True(await db.Items.AnyAsync(item => item.Id == page.Id, TestCancellation));
        // Telegram can expire the acknowledgement while the delete confirmation is still valid.
        telegram.RejectAcknowledgements = true;
        await telegram.SendAsync(Callback(7, prompt, "Confirm Delete"));
        Assert.Equal("Item deleted.", telegram.Sent.Last().Text);
        Assert.False(await db.Items.AnyAsync(item => item.Id == page.Id, TestCancellation));
        await Assert.ThrowsAnyAsync<IOException>(() => blobs.VerifyAsync(snapshotDigest, BlobEncoding.ZstandardHtml, TestCancellation));
        using var deletedSnapshot = await client.GetAsync(pageLinks["View Snapshot"], TestCancellation);
        Assert.Equal(HttpStatusCode.NotFound, deletedSnapshot.StatusCode);
        // The background worker may embed the Vault page itself; no request may carry a search query.
        Assert.DoesNotContain(model.Requests, request => request.Payload.TryGetProperty("input", out var input) &&
            input.ValueKind == JsonValueKind.Array && input.EnumerateArray().Any(text => text.GetString() is "quince" or "absentword" || text.GetString()!.StartsWith("qqq", StringComparison.Ordinal)));
    }

    /// <summary>Searches both photo request shapes and never stores a novel or duplicate query image, even on failure.</summary>
    [Fact]
    public async Task SimilarUsesCaptionAndReplyImagesWithoutPersistingQueries()
    {
        var png = CreateRaster(isJpeg: false);
        var jpeg = CreateRaster(isJpeg: true);
        using var telegram = new TelegramFixture(getFile: fileId => fileId switch
        {
            "novel" => FileReply("photos/query.jpg", jpeg.Length),
            "stored" => FileReply("documents/query.png", png.Length),
            "invalid" => FileReply("photos/invalid.jpg", 1),
            _ => throw new InvalidOperationException("Unexpected file request."),
        }, download: path => path switch
        {
            "photos/query.jpg" => Download(jpeg),
            "documents/query.png" => Download(png),
            "photos/invalid.jpg" => Download([1]),
            _ => throw new InvalidOperationException("Unexpected file download."),
        });
        using var origin = new UrlCaptureFixture(_ => throw new InvalidOperationException("Recall must not fetch source links."));
        await using var database = await OwnerBootstrapTestDatabase.CreateAsync();
        using var storage = new TestBlobDirectory();
        await using var app = CreateApp(database, storage, telegram, origin, SigningKey);
        await using var scope = app.Services.CreateAsyncScope();
        var capture = scope.ServiceProvider.GetRequiredService<CaptureService>();
        await capture.SaveImageAsync(new("Vault", null, png, ImageUrl, null, PageUrl, null, "Orchard image"), TestCancellation);
        var before = Files(storage);
        await using var db = database.CreateContext();
        var initial = await LibraryCountsAsync(db);
        await telegram.SendAsync(
            Message(1, new { caption = "/similar@example_bot", photo = new[] { Photo("small", 4, 2), Photo("novel", 24, 12) } }),
            Message(2, new { text = "/similar", reply_to_message = ImageMessage(99, Document("stored", "image/png", png.Length)) }),
            Message(3, new { text = "/similar", reply_to_message = ImageMessage(99, Document("different-chat", "image/png"), OtherId) }),
            Message(4, new { caption = "/similar", document = Document("too-large", "image/png", 8_388_609) }),
            Message(5, new { caption = "/similar", photo = new[] { Photo("invalid", 24, 12) } }),
            Message(6, new { caption = "/similar", photo = new[] { Photo("wrong-sender", 24, 12) } }, OtherId));

        Assert.Equal(["novel", "stored", "invalid"], telegram.FileIds);
        Assert.Equal(["photos/query.jpg", "documents/query.png", "photos/invalid.jpg"], telegram.DownloadPaths);
        Assert.Equal([1, 2, 3, 4, 5], telegram.Replies.Select(ReplyTo));
        Assert.All(telegram.Sent.Take(2), result =>
        {
            Assert.StartsWith("1. Orchard image", result.Text);
            Assert.Equal(PageUrl, Buttons(result.Body, "url")["Source Page"]);
        });
        Assert.StartsWith("Send a photo", telegram.Sent.ElementAt(2).Text);
        Assert.All(telegram.Sent.Skip(3), failure => Assert.Equal("Could not complete the search.", failure.Text));
        Assert.Equal(initial, await LibraryCountsAsync(db));
        Assert.Equal(before, Files(storage));
        var novelDigest = Convert.ToHexStringLower(SHA256.HashData(jpeg));
        Assert.False(await db.Assets.AnyAsync(asset => asset.Sha256 == novelDigest, TestCancellation));
    }

    /// <summary>Buttons and replies are scoped to the original item and sent message. Deletion preserves shared media.</summary>
    [Fact]
    public async Task CallbacksFindSimilarTagAndDeleteWithScopeExpiryAndReplayChecks()
    {
        var clock = new AuthClock();
        var bytes = CreateRaster(isJpeg: false);
        using var telegram = new TelegramFixture();
        var originRequests = 0;
        using var origin = new UrlCaptureFixture(_ =>
        {
            Interlocked.Increment(ref originRequests);
            throw new InvalidOperationException("Action replies must not start capture.");
        });
        await using var database = await OwnerBootstrapTestDatabase.CreateAsync();
        using var storage = new TestBlobDirectory();
        await using var app = CreateApp(database, storage, telegram, origin, SigningKey, clock: clock);
        await using var scope = app.Services.CreateAsyncScope();
        var capture = scope.ServiceProvider.GetRequiredService<CaptureService>();
        var first = await capture.SaveImageAsync(new("Vault", null, bytes, ImageUrl, null, PageUrl, null, "Quince"), TestCancellation);
        var other = await capture.SaveImageAsync(new("Vault", null, bytes, "https://images.test/pear.png", null, "https://publication.test/pear", null, "Pear"), TestCancellation);
        var sharedFiles = Files(storage);
        Assert.Equal(2, sharedFiles.Length);
        await using var db = database.CreateContext();
        Assert.Equal(1, await db.Assets.CountAsync(TestCancellation));

        await telegram.SendAsync(Message(1, new { text = "/search quince" }));
        var firstResult = Assert.Single(telegram.Sent);
        await telegram.SendAsync(Callback(2, firstResult, "Find Similar"));
        var otherResult = telegram.Sent.Last();
        Assert.StartsWith("1. Pear", otherResult.Text);
        Assert.Equal("https://publication.test/pear", Buttons(otherResult.Body, "url")["Source Page"]);
        Assert.Empty(telegram.FileIds);

        await telegram.SendAsync(Callback(3, firstResult, "Add Tag", sender: OtherId),
            Callback(4, firstResult, "Add Tag", origin: firstResult.AsIncoming(chatType: "group")),
            Callback(5, firstResult, "Add Tag", origin: otherResult.AsIncoming()),
            Callback(6, firstResult, "Add Tag", origin: firstResult.AsIncoming(date: 0)));
        Assert.Equal(2, telegram.Sent.Count);
        Assert.Equal(["2", "5", "6"], telegram.Answers.Select(answer => answer.GetProperty("callback_query_id").GetString()));

        await telegram.SendAsync(Callback(7, firstResult, "Add Tag"));
        var tagPrompt = telegram.Sent.Last();
        Assert.True(tagPrompt.Body.GetProperty("reply_markup").GetProperty("force_reply").GetBoolean());
        await telegram.SendAsync(Message(8, new { text = "not a reply" }),
            Message(9, new { text = "https://publication.test/wrong-message", reply_to_message = tagPrompt.AsIncoming(messageId: firstResult.Id) }),
            Message(10, new { text = "wrong sender", reply_to_message = tagPrompt.AsIncoming() }, OtherId),
            Message(11, new { text = "wrong chat", reply_to_message = tagPrompt.AsIncoming() }, chatId: OtherId),
            Message(12, new { text = "wrong nested chat", reply_to_message = tagPrompt.AsIncoming(chatId: OtherId) }),
            Message(13, new { text = new string('t', 257), reply_to_message = tagPrompt.AsIncoming() }));
        Assert.Empty(await db.ItemTags.ToListAsync(TestCancellation));
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE item_tags ADD CONSTRAINT test_reject_tag CHECK (false)", TestCancellation);
        await telegram.SendAsync(Message(14, new { text = "  orchard notes  ", reply_to_message = tagPrompt.AsIncoming() }));
        Assert.Equal("Could not add the tag. Reply with the same tag to retry.", telegram.Sent.Last().Text);
        Assert.Empty(await db.Tags.ToListAsync(TestCancellation));
        await db.Database.ExecuteSqlRawAsync("ALTER TABLE item_tags DROP CONSTRAINT test_reject_tag", TestCancellation);
        await telegram.SendAsync(Message(15, new { text = "change after failure", reply_to_message = tagPrompt.AsIncoming() }));
        Assert.Equal("Reply with the same tag to retry.", telegram.Sent.Last().Text);
        await telegram.SendAsync(Message(16, new { text = "orchard notes", reply_to_message = tagPrompt.AsIncoming() }),
            Message(17, new { text = "https://publication.test/replayed-tag", reply_to_message = tagPrompt.AsIncoming() }));
        var tag = Assert.Single(await CurationService.ReadTagsAsync(db, first.Id, TestCancellation));
        Assert.Equal(("orchard notes", "manual"), (tag.Name, tag.Source));
        Assert.Empty(await CurationService.ReadTagsAsync(db, other.Id, TestCancellation));
        Assert.Equal(StaleAction, telegram.Sent.Last().Text);

        await telegram.SendAsync(Callback(18, otherResult, "Add Tag"), Callback(19, firstResult, "Delete"));
        var pending = telegram.Sent.TakeLast(2).ToArray();
        var expiredTagPrompt = pending[0];
        var expiredDeletePrompt = pending[1];
        Assert.Equal(2, await db.Items.CountAsync(TestCancellation));
        clock.Advance(TimeSpan.FromMinutes(5));
        await telegram.SendAsync(Message(20, new { text = "https://publication.test/stale-tag", reply_to_message = expiredTagPrompt.AsIncoming() }),
            Callback(21, expiredDeletePrompt, "Confirm Delete"));
        Assert.Equal(StaleAction, telegram.Sent.Last().Text);
        Assert.Equal(StaleAction, telegram.Answers.Last().GetProperty("text").GetString());
        Assert.Equal(2, await db.Items.CountAsync(TestCancellation));
        Assert.Empty(await CurationService.ReadTagsAsync(db, other.Id, TestCancellation));
        Assert.Equal(0, originRequests);

        clock.Advance(TimeSpan.FromMinutes(10));
        await telegram.SendAsync(Callback(22, otherResult, "Delete"), Message(23, new { text = "/search quince" }));
        Assert.Equal(StaleAction, telegram.Answers.Last().GetProperty("text").GetString());
        var freshResult = telegram.Sent.Last();
        await telegram.SendAsync(Callback(24, freshResult, "Delete"));
        var freshPrompt = telegram.Sent.Last();
        await telegram.SendAsync(Callback(25, freshPrompt, "Confirm Delete", origin: freshResult.AsIncoming()),
            Callback(26, freshPrompt, "Confirm Delete", sender: OtherId));
        Assert.Equal(2, await db.Items.CountAsync(TestCancellation));
        await telegram.SendAsync(Callback(27, freshPrompt, "Confirm Delete"), Callback(28, freshPrompt, "Confirm Delete"));
        Assert.Equal("Item deleted.", telegram.Sent.Last().Text);
        Assert.Equal(StaleAction, telegram.Answers.Last().GetProperty("text").GetString());
        Assert.Equal(other.Id, await db.Items.Select(item => item.Id).SingleAsync(TestCancellation));
        Assert.Empty(await db.ItemTags.ToListAsync(TestCancellation));
        Assert.Equal(sharedFiles, Files(storage));
        Assert.Equal(1, await db.Assets.CountAsync(TestCancellation));

        await telegram.SendAsync(Message(29, new { text = "/search pear" }));
        await telegram.SendAsync(Callback(30, telegram.Sent.Last(), "Delete"));
        var lastReferencePrompt = telegram.Sent.Last();
        var beforeDelete = await LibraryCountsAsync(db);
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TABLE test_block_asset_delete (asset_id uuid REFERENCES assets(id));
            INSERT INTO test_block_asset_delete (asset_id) SELECT id FROM assets;
            """, TestCancellation);
        await telegram.SendAsync(Callback(31, lastReferencePrompt, "Confirm Delete"));
        Assert.Equal("Could not complete the action. Try again.", telegram.Sent.Last().Text);
        Assert.Equal(beforeDelete, await LibraryCountsAsync(db));
        Assert.Equal(sharedFiles, Files(storage));
        await db.Database.ExecuteSqlRawAsync("DROP TABLE test_block_asset_delete", TestCancellation);
        await telegram.SendAsync(Callback(32, lastReferencePrompt, "Confirm Delete"));
        Assert.Equal("Item deleted.", telegram.Sent.Last().Text);
        Assert.Empty(Files(storage));
        Assert.Equal((0, 0, 0), await LibraryCountsAsync(db));
    }

    /// <summary>Evicts the oldest entries once the action state reaches its process-local bound.</summary>
    [Fact]
    public void ActionStateEvictsOldestEntryWhenFull()
    {
        var clock = new AuthClock();
        var state = new TelegramActionState(clock);
        var itemId = Guid.NewGuid();
        var firstButtonId = TelegramActionState.CreateButtonId();
        var firstScope = new TelegramActionScope(OwnerId, OwnerId, 1);
        state.BindButton(firstButtonId, new TelegramButton(TelegramButtonKind.AddTag, itemId), firstScope);
        state.BindTagPrompt(itemId, firstScope);

        string lastButtonId = "";
        TelegramActionScope lastScope = default;
        for (var index = 2; index <= 257; index++)
        {
            clock.Advance(TimeSpan.FromMilliseconds(1));
            lastButtonId = TelegramActionState.CreateButtonId();
            lastScope = new TelegramActionScope(OwnerId, OwnerId, index);
            state.BindButton(lastButtonId, new TelegramButton(TelegramButtonKind.AddTag, itemId), lastScope);
            state.BindTagPrompt(itemId, lastScope);
        }

        Assert.Null(state.FindButton(firstButtonId, firstScope));
        Assert.Null(state.FindTagPrompt(firstScope));
        Assert.NotNull(state.FindButton(lastButtonId, lastScope));
        Assert.NotNull(state.FindTagPrompt(lastScope));
    }

    /// <summary>Builds a button update from the exact data the Bot API sent to the owner.</summary>
    private static object Callback(int id, SentMessage sent, string label, long sender = OwnerId, object? origin = null) => new
    {
        update_id = id,
        callback_query = new
        {
            id = id.ToString(System.Globalization.CultureInfo.InvariantCulture),
            from = new { id = sender, is_bot = false, first_name = "Sender" },
            message = origin ?? sent.AsIncoming(),
            chat_instance = "private-chat-fixture",
            data = Buttons(sent.Body, "callback_data")[label],
        },
    };

    /// <summary>Builds an original image message nested inside a Telegram reply.</summary>
    private static object ImageMessage(int id, object document, long chatId = OwnerId) => new
    {
        message_id = id,
        date = 1,
        from = new { id = chatId, is_bot = false, first_name = "Sender" },
        chat = new { id = chatId, type = "private" },
        document,
    };

    /// <summary>Reads committed item, asset, and enrichment job counts.</summary>
    private static async Task<(int Items, int Assets, int Jobs)> LibraryCountsAsync(VioletDbContext db) =>
        (await db.Items.CountAsync(TestCancellation), await db.Assets.CountAsync(TestCancellation), await db.EnrichmentJobs.CountAsync(TestCancellation));

    /// <summary>Lists owned blob files without depending on the shard layout.</summary>
    private static string[] Files(TestBlobDirectory storage) => [.. Directory.GetFiles(storage.Path, "*", SearchOption.AllDirectories).Order()];
}
