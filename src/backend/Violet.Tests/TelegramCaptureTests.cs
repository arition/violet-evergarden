using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Violet.Api;
using Violet.Infrastructure.Ingestion;
using Violet.Infrastructure.Persistence.Entities;
using Violet.Infrastructure.UrlCapture;
using Xunit;
using static Violet.Tests.OwnerAuthTestHost;

namespace Violet.Tests;

/// <summary>Feeds private messages through the polling worker, capture pipeline, and real signed reads.</summary>
public sealed class TelegramCaptureTests
{
    internal const long OwnerId = 4_294_967_301;
    internal const long OtherId = OwnerId + 1;
    private const string Token = "123456789:synthetic-capture-token";
    internal const string SigningKey = "000102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f";
    private const string Story = "Volunteers counted three kinds of moss along the river and recorded the location of each patch before the water rose.";

    /// <summary>Every supported payload creates a permanent item and returns buttons that open the saved resource.</summary>
    [Fact]
    public async Task OwnerMessagesSaveUrlsForwardedPostsPhotosAndOriginalDocumentsToVault()
    {
        const string bare = "https://publication.test/bare";
        const string embedded = "https://publication.test/embedded";
        const string forwarded = "https://publication.test/forwarded";
        const string captioned = "https://publication.test/captioned";
        const string prefix = "📎 Read this: ";
        var jpeg = CreateRaster(isJpeg: true);
        var png = CreateRaster(isJpeg: false);
        using var telegram = new TelegramFixture([
            Message(1, new { text = bare }),
            Message(2, new { text = prefix + embedded + " for details", entities = new[] { new { type = "url", offset = prefix.Length, length = embedded.Length } } }),
            Message(3, new { text = "Article", entities = new[] { new { type = "text_link", offset = 0, length = 7, url = forwarded } }, forward_origin = ForwardedFrom(OtherId) }),
            Message(4, new { photo = new[] { Photo("small", 8, 4), Photo("large", 24, 12) }, caption = "https://publication.test/ignored-photo-caption", forward_origin = ForwardedFrom(OtherId) }),
            Message(5, new { document = Document("original", "image/png", png.Length), caption = "https://publication.test/ignored-document-caption" }),
            Message(6, new { document = Document("pdf", "application/pdf"), caption = "Page", caption_entities = new[] { new { type = "text_link", offset = 0, length = 4, url = captioned } } }),
        ], fileId => fileId switch
        {
            "large" => FileReply("photos/file_2.jpg", jpeg.Length),
            "original" => FileReply("documents/file_3.png", png.Length),
            _ => throw new InvalidOperationException("Unexpected file request."),
        }, path => path == "photos/file_2.jpg" ? Download(jpeg) : Download(png));
        using var origin = new UrlCaptureFixture(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent($"<title>River notes</title><article><p>{Story}</p></article>", Encoding.UTF8, "text/html"),
        });
        await using var database = await OwnerBootstrapTestDatabase.CreateAsync();
        using var storage = new TestBlobDirectory();
        await using var app = CreateApp(database, storage, telegram, origin, SigningKey);
        using var client = CreateReadClient(app);
        await telegram.WaitForBatchAsync();

        await using var db = database.CreateContext();
        var items = await db.Items.ToListAsync(TestCancellation);
        Assert.Equal(6, items.Count);
        Assert.All(items, item =>
        {
            Assert.Equal(StorageTier.Vault, item.Tier);
            Assert.Null(item.ExpiresAt);
        });
        Assert.Equal(["large", "original"], telegram.FileIds);
        Assert.Equal(["photos/file_2.jpg", "documents/file_3.png"], telegram.DownloadPaths);
        var replies = telegram.Replies.ToArray();
        Assert.Equal([1, 2, 3, 4, 5, 6], replies.Select(ReplyTo));
        Assert.All(replies, reply =>
        {
            Assert.Equal("Saved to Vault.", reply.GetProperty("text").GetString());
            Assert.Contains("Add Tag", Buttons(reply, "callback_data").Keys);
            Assert.Contains("Delete", Buttons(reply, "callback_data").Keys);
        });

        foreach (var (url, messageId) in new[] { (bare, 1), (embedded, 2), (forwarded, 3), (captioned, 6) })
        {
            var page = Assert.Single(items, item => item.CanonicalUrl == url);
            Assert.Equal(ItemKind.Webpage, page.Kind);
            Assert.Contains(Story, page.ReadableMarkdown);
            var buttons = Buttons(replies[messageId - 1], "url");
            Assert.Equal(url, buttons["Open Original"]);
            Assert.Equal(2, buttons.Count);
            using var snapshot = await ReadSignedAsync(client, buttons["View Snapshot"], $"/api/snapshots/{page.Id:D}/raw", "text/html");
            Assert.Contains(Story, await snapshot.Content.ReadAsStringAsync(TestCancellation));
        }

        foreach (var (bytes, mimeType, messageId) in new[] { (jpeg, "image/jpeg", 4), (png, "image/png", 5) })
        {
            var asset = await db.Assets.SingleAsync(asset => asset.MimeType == mimeType, TestCancellation);
            var image = Assert.Single(items, item => item.PrimaryAssetId == asset.Id);
            Assert.Equal(ItemKind.Image, image.Kind);
            Assert.Null(image.CanonicalUrl);
            var button = Assert.Single(Buttons(replies[messageId - 1], "url"));
            Assert.Equal("View Image", button.Key);
            using var original = await ReadSignedAsync(client, button.Value, $"/api/media/{asset.Id:D}/raw", mimeType);
            Assert.Equal(bytes, await original.Content.ReadAsByteArrayAsync(TestCancellation));
        }
    }

    /// <summary>A failed insert can retry, but a lost confirmation must not repeat a committed capture.</summary>
    [Fact]
    public async Task DatabaseFailuresAndRejectedConfirmationsStillTellTheOwnerWhatWasSaved()
    {
        const string recovered = "https://publication.test/recovered";
        const string unavailable = "https://publication.test/unavailable";
        await using var database = await OwnerBootstrapTestDatabase.CreateAsync();
        await using var db = database.CreateContext();
        // Sequence increments survive rollback, so only the first insert for the recoverable page fails.
        await db.Database.ExecuteSqlRawAsync("""
            CREATE SEQUENCE capture_attempt;
            CREATE FUNCTION interrupt_capture() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN
                IF NEW.canonical_url LIKE '%/unavailable' OR nextval('capture_attempt') = 1 THEN
                    RAISE EXCEPTION 'temporary database failure' USING ERRCODE = '40001';
                END IF;
                RETURN NEW;
            END;
            $$;
            CREATE TRIGGER interrupt_capture BEFORE INSERT ON items FOR EACH ROW EXECUTE FUNCTION interrupt_capture();
            """, TestCancellation);
        using var telegram = new TelegramFixture { RejectKeyboardReplies = true };
        var published = true;
        using var origin = new UrlCaptureFixture(_ => !published ? new HttpResponseMessage(HttpStatusCode.Gone) : new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent($"<title>River notes</title><article><p>{Story}</p></article>", Encoding.UTF8, "text/html"),
        });
        using var storage = new TestBlobDirectory();
        await using var app = CreateApp(database, storage, telegram, origin, SigningKey);
        using var client = CreateReadClient(app);
        await telegram.SendAsync(Message(1, new { text = recovered }), Message(2, new { text = unavailable }));

        // The original message can still be confirmed after the publisher removes the page.
        published = false;
        await telegram.SendAsync(Message(1, new { text = recovered }, updateId: 3));
        Assert.Equal(recovered, await db.Items.Select(item => item.CanonicalUrl).SingleAsync(TestCancellation));
        Assert.Equal([1, 2, 1], telegram.Replies.Select(ReplyTo));
        Assert.Collection(telegram.Sent,
            reply => Assert.Equal("Saved to Vault.", reply.Text),
            reply => Assert.Contains("Check your library", reply.Text),
            reply => Assert.Equal("Saved to Vault.", reply.Text));
    }

    /// <summary>Without a key, captures still succeed, with actions and without signed links.</summary>
    [Fact]
    public async Task MissingSigningKeyOmitsSignedButtonsWithoutBlockingCapture()
    {
        const string page = "https://publication.test/unsigned";
        var png = CreateRaster(isJpeg: false);
        using var telegram = new TelegramFixture([Message(1, new { text = page }), Message(2, new { document = Document("image", null) })],
            _ => FileReply("documents/image.png"), _ => StreamWithoutLength(png));
        using var origin = new UrlCaptureFixture(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent($"<title>River notes</title><article><p>{Story}</p></article>", Encoding.UTF8, "text/html"),
        });
        await using var database = await OwnerBootstrapTestDatabase.CreateAsync();
        using var storage = new TestBlobDirectory();
        await using var app = CreateApp(database, storage, telegram, origin, signingKey: null);
        using var client = CreateReadClient(app);
        await telegram.WaitForBatchAsync();

        await using var db = database.CreateContext();
        Assert.Equal(2, await db.Items.CountAsync(item => item.Tier == StorageTier.Vault, TestCancellation));
        Assert.Collection(telegram.Replies,
            reply => Assert.Equal(new KeyValuePair<string, string>("Open Original", page), Assert.Single(Buttons(reply, "url"))),
            reply => Assert.Empty(Buttons(reply, "url")));
        Assert.All(telegram.Replies, reply => Assert.Equal("Saved to Vault.", reply.GetProperty("text").GetString()));
    }

    /// <summary>Unauthorized forwards, unsupported commands, rejected URLs and invalid downloads cannot create items.</summary>
    [Fact]
    public async Task UnauthorizedAndInvalidPayloadsDoNotReachStorageOrLeakBotDetails()
    {
        const string privateDescription = "private-description-marker";
        var png = CreateRaster(isJpeg: false);
        using var telegram = new TelegramFixture([
            Message(1, new { document = Document("unauthorized", "image/png"), forward_origin = ForwardedFrom(OwnerId) }, OtherId),
            Message(2, new { text = "/unknown https://publication.test/ignored" }),
            Message(3, new { caption = "/unknown", photo = new[] { Photo("command-photo", 24, 12) } }),
            Message(4, new { text = "http://127.0.0.1/rejected" }),
            Message(5, new { document = Document("oversize", "image/png", CaptureService.MaxImageBytes + 1) }),
            Message(6, new { document = Document("metadata-too-large", "image/png") }),
            Message(7, new { document = Document("invalid-path", "image/png") }),
            Message(8, new { document = Document("redirect", "image/png") }),
            Message(9, new { document = Document("bad-bytes", "image/png") }),
            Message(10, new { document = Document("mismatched-type", "image/jpeg") }),
            Message(11, new { document = Document("bad-length", "image/png") }),
            Message(12, new { document = Document("api-error", "image/png") }),
            Message(13, new { document = Document("large-stream", "image/png") }),
        ], fileId => fileId switch
        {
            "metadata-too-large" => FileReply("documents/oversize.png", CaptureService.MaxImageBytes + 1),
            "invalid-path" => FileReply("/documents/invalid.png"),
            "redirect" or "bad-bytes" or "mismatched-type" or "large-stream" => FileReply($"documents/{fileId}.png"),
            "bad-length" => FileReply("documents/bad-length.png", png.Length - 1),
            "api-error" => new HttpResponseMessage(HttpStatusCode.BadRequest)
            {
                Content = JsonContent.Create(new { ok = false, error_code = 400, description = $"{Token} {privateDescription}" }),
            },
            _ => throw new InvalidOperationException("Unexpected file request."),
        }, path => path switch
        {
            "documents/redirect.png" => new HttpResponseMessage(HttpStatusCode.Found) { Headers = { Location = new Uri("https://elsewhere.test/file") } },
            "documents/bad-bytes.png" => Download("Not an image."u8.ToArray()),
            "documents/mismatched-type.png" => Download(png),
            "documents/bad-length.png" => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(png) { Headers = { ContentLength = png.Length - 1 } },
            },
            "documents/large-stream.png" => new HttpResponseMessage(HttpStatusCode.OK) { Content = OversizedStream() },
            _ => throw new InvalidOperationException("Unexpected download."),
        });
        var originRequests = 0;
        using var origin = new UrlCaptureFixture(_ =>
        {
            Interlocked.Increment(ref originRequests);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        await using var database = await OwnerBootstrapTestDatabase.CreateAsync();
        using var storage = new TestBlobDirectory();
        using var logs = new TestLogs();
        await using var app = CreateApp(database, storage, telegram, origin, SigningKey, logs);
        using var client = CreateReadClient(app);
        await telegram.WaitForBatchAsync();

        await using var db = database.CreateContext();
        Assert.Empty(await db.Items.ToListAsync(TestCancellation));
        Assert.Empty(await db.Assets.ToListAsync(TestCancellation));
        Assert.Empty(Directory.EnumerateFiles(storage.Path, "*", SearchOption.AllDirectories));
        Assert.Equal(0, originRequests);
        Assert.Equal(["metadata-too-large", "invalid-path", "redirect", "bad-bytes", "mismatched-type", "bad-length", "api-error", "large-stream"], telegram.FileIds);
        Assert.Equal(["documents/redirect.png", "documents/bad-bytes.png", "documents/mismatched-type.png", "documents/bad-length.png",
            "documents/large-stream.png"], telegram.DownloadPaths);
        Assert.Equal(Enumerable.Range(4, 10), telegram.Replies.Select(ReplyTo));
        Assert.All(telegram.Replies, reply =>
        {
            Assert.Equal("Could not save to Vault.", reply.GetProperty("text").GetString());
            Assert.False(reply.TryGetProperty("reply_markup", out _));
        });
        Assert.DoesNotContain(logs.Entries, message => message.Contains(Token, StringComparison.Ordinal) ||
            message.Contains(privateDescription, StringComparison.Ordinal));
    }

    /// <summary>Replaces only outbound transports; the hosted worker and signed endpoints are unchanged.</summary>
    internal static WebApplicationFactory<Program> CreateApp(OwnerBootstrapTestDatabase database, TestBlobDirectory storage,
        TelegramFixture telegram, UrlCaptureFixture origin, string? signingKey, TestLogs? logs = null, AuthClock? clock = null) =>
        Create(database, clock: clock, blobRoot: storage.Path, isSeeded: false).WithWebHostBuilder(builder => builder
            .ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TelegramBot:Token"] = Token,
                ["TelegramBot:OwnerUserId"] = FormattableString.Invariant($"{OwnerId}"),
                ["SignedLinks:SigningKey"] = signingKey,
                ["Renderer:BaseUrl"] = null,
                ["HybridSearch:AllowExternalQueryEmbeddings"] = "false",
            }))
            .ConfigureServices(services =>
            {
                services.AddSingleton(new PublicHttpFetcher(origin));
                services.AddHttpClient(TelegramBotServices.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => telegram);
            })
            .ConfigureLogging(logging =>
            {
                if (logs is not null)
                {
                    logging.AddProvider(logs);
                }
            }));

    /// <summary>Opens signed resources without owner-session cookies.</summary>
    internal static HttpClient CreateReadClient(WebApplicationFactory<Program> app) => app.CreateClient(new WebApplicationFactoryClientOptions
    {
        BaseAddress = new Uri(Origin),
        HandleCookies = false,
        AllowAutoRedirect = false,
    });

    /// <summary>Verifies the button is scoped to the expected resource and can be opened without signing in.</summary>
    internal static async Task<HttpResponseMessage> ReadSignedAsync(HttpClient client, string url, string path, string mimeType)
    {
        var uri = new Uri(url);
        Assert.Equal(Origin, uri.GetLeftPart(UriPartial.Authority));
        Assert.Equal(path, uri.AbsolutePath);
        var response = await client.GetAsync(uri, TestCancellation);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(mimeType, response.Content.Headers.ContentType?.MediaType);
        return response;
    }

    /// <summary>Reads the URL or callback payloads sent in an inline keyboard.</summary>
    internal static Dictionary<string, string> Buttons(JsonElement reply, string property) => reply.GetProperty("reply_markup")
        .GetProperty("inline_keyboard").EnumerateArray().SelectMany(row => row.EnumerateArray()).Where(button => button.TryGetProperty(property, out _))
        .ToDictionary(button => button.GetProperty("text").GetString()!, button => button.GetProperty(property).GetString()!);

    /// <summary>Reads the incoming message ID to which the confirmation is attached.</summary>
    internal static int ReplyTo(JsonElement reply) => reply.GetProperty("reply_parameters").GetProperty("message_id").GetInt32();

    /// <summary>Builds an update with a private chat and an independent top-level sender.</summary>
    internal static object Message(int id, object payload, long sender = OwnerId, long chatId = OwnerId, string chatType = "private", int? updateId = null)
    {
        var message = JsonSerializer.SerializeToElement(payload).EnumerateObject()
            .ToDictionary(field => field.Name, field => (object)field.Value);
        message.Add("message_id", id);
        message.Add("date", 1);
        message.Add("from", new { id = sender, is_bot = false, first_name = "Sender" });
        message.Add("chat", new { id = chatId, type = chatType });
        return new { update_id = updateId ?? id, message };
    }

    /// <summary>Describes a forwarded post with a separate author ID.</summary>
    private static object ForwardedFrom(long author) => new
    {
        type = "user",
        date = 1,
        sender_user = new { id = author, is_bot = false, first_name = "Author" },
    };

    /// <summary>Describes one variant of a Telegram-compressed photo.</summary>
    internal static object Photo(string id, int width, int height) => new { file_id = id, file_unique_id = $"unique-{id}", width, height };

    /// <summary>Describes the original document file, including optional Telegram metadata.</summary>
    internal static object Document(string id, string? mimeType, long? size = null) => new
    {
        file_id = id,
        file_unique_id = $"unique-{id}",
        mime_type = mimeType,
        file_size = size,
    };

    /// <summary>Returns fixture metadata from Telegram's getFile method.</summary>
    internal static HttpResponseMessage FileReply(string path, long? size = null) => JsonReply(new
    {
        file_id = "file",
        file_unique_id = "file-unique",
        file_path = path,
        file_size = size,
    });

    /// <summary>Returns the original bytes without a media type header.</summary>
    internal static HttpResponseMessage Download(byte[] bytes) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };

    /// <summary>Streams original bytes without advertising a Content-Length header.</summary>
    private static HttpResponseMessage StreamWithoutLength(byte[] bytes) => new(HttpStatusCode.OK)
    {
        Content = new StreamContent(new UnseekableMemoryStream(bytes)),
    };

    /// <summary>Streams more than 16 MiB without advertising a length or keeping the fixture body in memory.</summary>
    private static StreamContent OversizedStream()
    {
        var compressed = new MemoryStream();
        using (var writer = new DeflateStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
        {
            var block = new byte[16 * 1024];
            for (var written = 0; written < CaptureService.MaxImageBytes; written += block.Length)
            {
                writer.Write(block);
            }
            writer.WriteByte(0);
        }
        compressed.Position = 0;
        return new StreamContent(new DeflateStream(compressed, CompressionMode.Decompress));
    }

    /// <summary>Wraps a result in the Bot API success envelope.</summary>
    private static HttpResponseMessage JsonReply(object result) => new(HttpStatusCode.OK) { Content = JsonContent.Create(new { ok = true, result }) };

    /// <summary>Creates a small synthetic raster in the format sent by the test.</summary>
    internal static byte[] CreateRaster(bool isJpeg)
    {
        var image = TestRasters.Solid(24, 12, 40, 70, 110);
        return isJpeg ? TestRasters.Jpeg(image) : TestRasters.Png(image);
    }

    /// <summary>Serves scripted Bot API batches and records outgoing messages and callback acknowledgements.</summary>
    internal sealed class TelegramFixture : HttpMessageHandler
    {
        private readonly Channel<object[]> pending = Channel.CreateUnbounded<object[]>();
        private readonly Channel<int> acknowledgedOffsets = Channel.CreateUnbounded<int>();
        private readonly Func<string, HttpResponseMessage>? getFile;
        private readonly Func<string, HttpResponseMessage>? download;
        private int nextMessageId = 100;
        internal ConcurrentQueue<string> FileIds { get; } = new();
        internal ConcurrentQueue<string> DownloadPaths { get; } = new();
        internal ConcurrentQueue<SentMessage> Sent { get; } = new();
        internal ConcurrentQueue<JsonElement> Answers { get; } = new();
        internal bool RejectAcknowledgements { get; set; }
        internal bool RejectKeyboardReplies { get; init; }
        internal IEnumerable<JsonElement> Replies => Sent.Select(message => message.Body);

        /// <summary>Optionally queues one batch before starting the host.</summary>
        internal TelegramFixture(object[]? initial = null, Func<string, HttpResponseMessage>? getFile = null,
            Func<string, HttpResponseMessage>? download = null)
        {
            this.getFile = getFile;
            this.download = download;
            if (initial is not null)
            {
                pending.Writer.TryWrite(initial);
            }
        }

        /// <summary>Waits for the next offset, which acknowledges the updates and their side effects.</summary>
        internal Task<int> WaitForBatchAsync() => acknowledgedOffsets.Reader.ReadAsync(TestCancellation).AsTask()
            .WaitAsync(TimeSpan.FromSeconds(25), TestCancellation);

        /// <summary>Supplies another batch and waits until the worker has handled it.</summary>
        internal async Task SendAsync(params object[] updates)
        {
            await pending.Writer.WriteAsync(updates, TestCancellation);
            var lastId = updates.Max(update => JsonSerializer.SerializeToElement(update).GetProperty("update_id").GetInt32());
            Assert.Equal(lastId + 1, await WaitForBatchAsync());
        }

        /// <inheritdoc />
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            Assert.Equal("https://api.telegram.org", uri.GetLeftPart(UriPartial.Authority));
            var path = uri.AbsolutePath;
            var filePrefix = $"/file/bot{Token}/";
            if (path.StartsWith(filePrefix, StringComparison.Ordinal))
            {
                Assert.Equal(HttpMethod.Get, request.Method);
                var relativePath = path[filePrefix.Length..];
                DownloadPaths.Enqueue(relativePath);
                return download?.Invoke(relativePath) ?? throw new InvalidOperationException("Unexpected file download.");
            }

            Assert.Equal(HttpMethod.Post, request.Method);
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken);
            switch (path)
            {
                case $"/bot{Token}/getUpdates":
                    if (body.TryGetProperty("offset", out var offset))
                    {
                        await acknowledgedOffsets.Writer.WriteAsync(offset.GetInt32(), cancellationToken);
                    }
                    return JsonReply(await pending.Reader.ReadAsync(cancellationToken));
                case $"/bot{Token}/getFile":
                    var id = body.GetProperty("file_id").GetString()!;
                    FileIds.Enqueue(id);
                    return getFile?.Invoke(id) ?? throw new InvalidOperationException("Unexpected file request.");
                case $"/bot{Token}/sendMessage":
                    Assert.Equal(OwnerId, body.GetProperty("chat_id").GetInt64());
                    if (RejectKeyboardReplies && body.TryGetProperty("reply_markup", out _))
                    {
                        throw new HttpRequestException("Confirmation unavailable.");
                    }
                    var sent = new SentMessage(Interlocked.Increment(ref nextMessageId), body);
                    Sent.Enqueue(sent);
                    return JsonReply(sent.AsIncoming());
                case $"/bot{Token}/answerCallbackQuery":
                    Answers.Enqueue(body);
                    if (RejectAcknowledgements)
                    {
                        return new HttpResponseMessage(HttpStatusCode.BadRequest)
                        {
                            Content = JsonContent.Create(new { ok = false, error_code = 400, description = "Query is too old" }),
                        };
                    }
                    return JsonReply(true);
                default:
                    throw new InvalidOperationException("Unexpected Bot API request.");
            }
        }
    }

    /// <summary>A sent message that the test can use as the origin of a callback or reply.</summary>
    internal sealed record SentMessage(int Id, JsonElement Body)
    {
        internal string Text => Body.GetProperty("text").GetString()!;

        /// <summary>Returns the Telegram message shape, with optional changes for negative scope tests.</summary>
        internal object AsIncoming(int? messageId = null, long chatId = OwnerId, string chatType = "private", int date = 1) => new
        {
            message_id = messageId ?? Id,
            date,
            chat = new { id = chatId, type = chatType },
            from = new { id = 123456789, is_bot = true, first_name = "Violet" },
            text = Text,
        };
    }

    /// <summary>Captures formatted log entries and exceptions so tests can check for accidental disclosure.</summary>
    internal sealed class TestLogs : ILoggerProvider, ILogger
    {
        internal ConcurrentQueue<string> Entries { get; } = new();

        /// <inheritdoc />
        public ILogger CreateLogger(string categoryName) => this;

        /// <inheritdoc />
        public bool IsEnabled(LogLevel logLevel) => true;

        /// <inheritdoc />
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        /// <inheritdoc />
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Enqueue($"{formatter(state, exception)} {exception}");

        /// <inheritdoc />
        public void Dispose() { }
    }

    /// <summary>Prevents StreamContent from deriving a Content-Length header from the underlying buffer.</summary>
    private sealed class UnseekableMemoryStream(byte[] bytes) : MemoryStream(bytes)
    {
        /// <inheritdoc />
        public override bool CanSeek => false;
    }
}
