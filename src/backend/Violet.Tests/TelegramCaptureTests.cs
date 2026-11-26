using System.Collections.Concurrent;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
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
    private const long OwnerId = 4_294_967_301;
    private const long OtherId = OwnerId + 1;
    private const string Token = "123456789:synthetic-capture-token";
    private const string SigningKey = "000102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f";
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
        var jpeg = await RasterAsync(jpeg: true);
        var png = await RasterAsync(jpeg: false);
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
        Assert.All(replies, reply => Assert.Equal("Saved to Vault.", reply.GetProperty("text").GetString()));

        foreach (var (url, messageId) in new[] { (bare, 1), (embedded, 2), (forwarded, 3), (captioned, 6) })
        {
            var page = Assert.Single(items, item => item.CanonicalUrl == url);
            Assert.Equal(ItemKind.Webpage, page.Kind);
            Assert.Contains(Story, page.ReadableMarkdown);
            var buttons = Buttons(replies[messageId - 1]);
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
            var button = Assert.Single(Buttons(replies[messageId - 1]));
            Assert.Equal("View Image", button.Key);
            using var original = await ReadSignedAsync(client, button.Value, $"/api/media/{asset.Id:D}/raw", mimeType);
            Assert.Equal(bytes, await original.Content.ReadAsByteArrayAsync(TestCancellation));
        }
    }

    /// <summary>Without a key, captures still succeed and only the original webpage link is offered.</summary>
    [Fact]
    public async Task MissingSigningKeyOmitsSignedButtonsWithoutBlockingCapture()
    {
        const string page = "https://publication.test/unsigned";
        var png = await RasterAsync(jpeg: false);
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
            reply => Assert.Equal(new KeyValuePair<string, string>("Open Original", page), Assert.Single(Buttons(reply))),
            reply => Assert.False(reply.TryGetProperty("reply_markup", out _)));
        Assert.All(telegram.Replies, reply => Assert.Equal("Saved to Vault.", reply.GetProperty("text").GetString()));
    }

    /// <summary>Unauthorized forwards, unsupported commands, rejected URLs and invalid downloads cannot create items.</summary>
    [Fact]
    public async Task UnauthorizedAndInvalidPayloadsDoNotReachStorageOrLeakBotDetails()
    {
        const string privateDescription = "private-description-marker";
        var png = await RasterAsync(jpeg: false);
        using var telegram = new TelegramFixture([
            Message(1, new { document = Document("unauthorized", "image/png"), forward_origin = ForwardedFrom(OwnerId) }, OtherId),
            Message(2, new { text = "/search https://publication.test/ignored" }),
            Message(3, new { caption = "/similar", photo = new[] { Photo("command-photo", 24, 12) } }),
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
    private static WebApplicationFactory<Program> CreateApp(OwnerBootstrapTestDatabase database, TestBlobDirectory storage,
        TelegramFixture telegram, UrlCaptureFixture origin, string? signingKey, TestLogs? logs = null) =>
        Create(database, blobRoot: storage.Path, isSeeded: false).WithWebHostBuilder(builder => builder
            .ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TelegramBot:Token"] = Token,
                ["TelegramBot:OwnerUserId"] = FormattableString.Invariant($"{OwnerId}"),
                ["SignedLinks:SigningKey"] = signingKey,
                ["Renderer:BaseUrl"] = null,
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
    private static HttpClient CreateReadClient(WebApplicationFactory<Program> app) => app.CreateClient(new WebApplicationFactoryClientOptions
    {
        BaseAddress = new Uri(Origin),
        HandleCookies = false,
        AllowAutoRedirect = false,
    });

    /// <summary>Verifies the button is scoped to the expected resource and can be opened without signing in.</summary>
    private static async Task<HttpResponseMessage> ReadSignedAsync(HttpClient client, string url, string path, string mimeType)
    {
        var uri = new Uri(url);
        Assert.Equal(Origin, uri.GetLeftPart(UriPartial.Authority));
        Assert.Equal(path, uri.AbsolutePath);
        var response = await client.GetAsync(uri, TestCancellation);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(mimeType, response.Content.Headers.ContentType?.MediaType);
        return response;
    }

    /// <summary>Reads URL actions and rejects callback payloads on any confirmation button.</summary>
    private static Dictionary<string, string> Buttons(JsonElement reply) => reply.GetProperty("reply_markup").GetProperty("inline_keyboard")
        .EnumerateArray().SelectMany(row => row.EnumerateArray()).ToDictionary(button => button.GetProperty("text").GetString()!, button =>
        {
            Assert.False(button.TryGetProperty("callback_data", out _));
            return button.GetProperty("url").GetString()!;
        });

    /// <summary>Reads the incoming message ID to which the confirmation is attached.</summary>
    private static int ReplyTo(JsonElement reply) => reply.GetProperty("reply_parameters").GetProperty("message_id").GetInt32();

    /// <summary>Builds an update with a private chat and an independent top-level sender.</summary>
    private static object Message(int id, object payload, long sender = OwnerId)
    {
        var message = JsonSerializer.SerializeToElement(payload).EnumerateObject()
            .ToDictionary(field => field.Name, field => (object)field.Value);
        message.Add("message_id", id);
        message.Add("date", 1);
        message.Add("from", new { id = sender, is_bot = false, first_name = "Sender" });
        message.Add("chat", new { id = OwnerId, type = "private" });
        return new { update_id = id, message };
    }

    /// <summary>Describes a forwarded post with a separate author ID.</summary>
    private static object ForwardedFrom(long author) => new
    {
        type = "user",
        date = 1,
        sender_user = new { id = author, is_bot = false, first_name = "Author" },
    };

    /// <summary>Describes one variant of a Telegram-compressed photo.</summary>
    private static object Photo(string id, int width, int height) => new { file_id = id, file_unique_id = $"unique-{id}", width, height };

    /// <summary>Describes the original document file, including optional Telegram metadata.</summary>
    private static object Document(string id, string? mimeType, long? size = null) => new
    {
        file_id = id,
        file_unique_id = $"unique-{id}",
        mime_type = mimeType,
        file_size = size,
    };

    /// <summary>Returns fixture metadata from Telegram's getFile method.</summary>
    private static HttpResponseMessage FileReply(string path, long? size = null) => JsonReply(new
    {
        file_id = "file",
        file_unique_id = "file-unique",
        file_path = path,
        file_size = size,
    });

    /// <summary>Returns the original bytes without a media type header.</summary>
    private static HttpResponseMessage Download(byte[] bytes) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };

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
    private static async Task<byte[]> RasterAsync(bool jpeg)
    {
        using var image = new Image<Rgba32>(24, 12, new Rgba32(40, 70, 110));
        using var stream = new MemoryStream();
        if (jpeg)
        {
            await image.SaveAsJpegAsync(stream, TestCancellation);
        }
        else
        {
            await image.SaveAsPngAsync(stream, TestCancellation);
        }
        return stream.ToArray();
    }

    /// <summary>Serves a single poll batch, records replies, and holds the next poll until host shutdown.</summary>
    private sealed class TelegramFixture(object[] updates, Func<string, HttpResponseMessage> getFile, Func<string, HttpResponseMessage> download)
        : HttpMessageHandler
    {
        private readonly TaskCompletionSource batchFinished = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int polls;
        internal ConcurrentQueue<string> FileIds { get; } = new();
        internal ConcurrentQueue<string> DownloadPaths { get; } = new();
        internal ConcurrentQueue<JsonElement> Replies { get; } = new();

        /// <summary>Waits for an offset acknowledging all updates in the batch.</summary>
        internal Task WaitForBatchAsync() => batchFinished.Task.WaitAsync(TimeSpan.FromSeconds(25), TestCancellation);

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
                return download(relativePath);
            }

            Assert.Equal(HttpMethod.Post, request.Method);
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(cancellationToken);
            switch (path)
            {
                case $"/bot{Token}/getUpdates":
                    if (Interlocked.Increment(ref polls) == 1)
                    {
                        return JsonReply(updates);
                    }
                    Assert.Equal(updates.Length + 1, body.GetProperty("offset").GetInt32());
                    batchFinished.TrySetResult();
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                    throw new InvalidOperationException("Expected the held poll to be canceled.");
                case $"/bot{Token}/getFile":
                    var id = body.GetProperty("file_id").GetString()!;
                    FileIds.Enqueue(id);
                    return getFile(id);
                case $"/bot{Token}/sendMessage":
                    Assert.Equal(OwnerId, body.GetProperty("chat_id").GetInt64());
                    Replies.Enqueue(body);
                    return JsonReply(new { message_id = 100, date = 1, chat = new { id = OwnerId, type = "private" } });
                default:
                    throw new InvalidOperationException("Unexpected Bot API request.");
            }
        }
    }

    /// <summary>Captures formatted log entries and exceptions so tests can check for accidental disclosure.</summary>
    private sealed class TestLogs : ILoggerProvider, ILogger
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
