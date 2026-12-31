using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Telegram.Bot.Types;
using Violet.Api;
using Xunit;

namespace Violet.Tests;

/// <summary>Runs the hosted service against a fake Telegram HTTP transport.</summary>
public sealed class TelegramPollingWorkerTests
{
    private const string Token = "123456789:synthetic-not-a-telegram-credential";
    private const string OwnerId = "4294967301";
    private const string PrivateContent = "private-content-marker";

    /// <summary>Missing or invalid credentials leave the worker off without a network attempt.</summary>
    [Theory]
    [InlineData(null, null)]
    [InlineData(null, OwnerId)]
    [InlineData(Token, null)]
    [InlineData(Token, "@owner")]
    [InlineData(Token, "0")]
    [InlineData(Token, "-123")]
    [InlineData(Token, "4503599627370496")]
    [InlineData("not-a-token", OwnerId)]
    [InlineData("123456789:", OwnerId)]
    [InlineData("123456789:unsafe/path", OwnerId)]
    public async Task IncompleteOrInvalidConfigurationDoesNotPoll(string? token, string? owner)
    {
        using var transport = new PollTransport((_, _) => Task.FromResult(Response("{\"ok\":true,\"result\":[]}")));
        using var host = CreateHost(transport, token, owner);
        using var deadline = CreateDeadline();

        await host.StartAsync(deadline.Token);
        await PollingCompletion(host).WaitAsync(deadline.Token);
        await host.StopAsync(deadline.Token);

        Assert.Empty(transport.Requests);
    }

    /// <summary>A configured self-hosted Bot API origin receives the polls in place of api.telegram.org.</summary>
    [Fact]
    public async Task ConfiguredApiBaseUrlReceivesPolls()
    {
        var polled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var transport = new PollTransport(async (_, cancellationToken) =>
        {
            polled.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            throw new InvalidOperationException("Expected the test to stop the held poll.");
        });
        using var host = CreateHost(transport, Token, OwnerId, apiBaseUrl: "http://bot-api.test:8081");
        using var deadline = CreateDeadline();

        await host.StartAsync(deadline.Token);
        await polled.Task.WaitAsync(deadline.Token);
        await host.StopAsync(deadline.Token);
        await PollingCompletion(host).WaitAsync(deadline.Token);

        var request = Assert.Single(transport.Requests);
        Assert.Equal(new Uri($"http://bot-api.test:8081/bot{Token}/getUpdates"), request.Uri);
    }

    /// <summary>A Bot API base URL that is not a plain HTTP(S) origin leaves polling off without a network attempt.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("bot-api.test:8081")]
    [InlineData("ftp://bot-api.test")]
    [InlineData("http://bot-api.test/prefix")]
    [InlineData("http://user:secret@bot-api.test")]
    [InlineData("http://bot-api.test/?token=1")]
    [InlineData("http://bot-api.test/#fragment")]
    public async Task InvalidApiBaseUrlDoesNotPoll(string apiBaseUrl)
    {
        var logs = new LogCapture();
        using var transport = new PollTransport((_, _) => Task.FromResult(Response("{\"ok\":true,\"result\":[]}")));
        using var host = CreateHost(transport, Token, OwnerId, logs, apiBaseUrl: apiBaseUrl);
        using var deadline = CreateDeadline();

        await host.StartAsync(deadline.Token);
        await PollingCompletion(host).WaitAsync(deadline.Token);
        await host.StopAsync(deadline.Token);

        Assert.Empty(transport.Requests);
        Assert.Contains(logs.Entries, entry => entry.Contains("TelegramBot:ApiBaseUrl", StringComparison.Ordinal));
    }

    /// <summary>Stops on rejected credentials and never includes the token or API description in logs.</summary>
    [Fact]
    public async Task RejectedCredentialsStopPollingWithoutLoggingSensitiveValues()
    {
        var logs = new LogCapture();
        using var transport = new PollTransport((_, _) => Task.FromResult(Response(
            $$$"""{"ok":false,"error_code":401,"description":"{{{Token}}} {{{PrivateContent}}}"}""", HttpStatusCode.Unauthorized)));
        using var host = CreateHost(transport, Token, OwnerId, logs);
        using var deadline = CreateDeadline();

        await host.StartAsync(deadline.Token);
        await PollingCompletion(host).WaitAsync(deadline.Token);
        await host.StopAsync(deadline.Token);

        Assert.Single(transport.Requests);
        Assert.Contains(logs.Entries, entry => entry.Contains("Polling stopped until restart", StringComparison.Ordinal));
        Assert.DoesNotContain(logs.Entries, entry => entry.Contains(Token, StringComparison.Ordinal) ||
            entry.Contains(PrivateContent, StringComparison.Ordinal));
    }

    /// <summary>Retries a failed poll, acknowledges rejected updates, and cancels an in-flight request on shutdown.</summary>
    [Fact]
    public async Task PollingRecoversDispatchesOnlyOwnerAndCancelsOnShutdown()
    {
        var inFlight = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var logs = new LogCapture();
        var handler = new RecordingHandler();
        using var transport = new PollTransport(async (request, cancellationToken) =>
        {
            switch (request)
            {
                case 1:
                    return Response($$$"""
                        {"ok":false,"error_code":429,"description":"{{{Token}}} {{{PrivateContent}}}","parameters":{"retry_after":2}}
                        """, HttpStatusCode.TooManyRequests);
                case 2:
                    throw new HttpRequestException($"Synthetic connection failure: {Token} {PrivateContent}");
                case 3:
                    return Response($$$"""
                        {"ok":true,"result":[
                          {"update_id":11,"message":{"message_id":1,"date":1,"from":{"id":9,"is_bot":false,"first_name":"Other"},"chat":{"id":9,"type":"private"},"text":"/search {{{PrivateContent}}}"}},
                          {"update_id":12,"message":{"message_id":2,"date":1,"from":{"id":9,"is_bot":false,"first_name":"Other"},"chat":{"id":9,"type":"private"},"text":"https://example.org/{{{PrivateContent}}}"}},
                          {"update_id":13,"message":{"message_id":3,"date":1,"from":{"id":{{{OwnerId}}},"is_bot":false,"first_name":"Owner"},"chat":{"id":{{{OwnerId}}},"type":"private"},"text":"/search {{{PrivateContent}}}"}},
                          {"update_id":14,"callback_query":{"id":"button","from":{"id":{{{OwnerId}}},"is_bot":false,"first_name":"Owner"},"chat_instance":"private","message":{"message_id":4,"date":1,"chat":{"id":{{{OwnerId}}},"type":"private"}},"data":"owner-action"}},
                          {"update_id":15,"callback_query":{"id":"wrong-sender","from":{"id":9,"is_bot":false,"first_name":"Other"},"chat_instance":"private","message":{"message_id":4,"date":1,"chat":{"id":{{{OwnerId}}},"type":"private"}},"data":"delete"}}
                        ]}
                        """);
                case 4:
                    return Response("""{"ok":true,"result":[]}""");
                case 5:
                    return Response($$$"""
                        {"ok":true,"result":[
                          {"update_id":3,"callback_query":{"id":"button-after-idle","from":{"id":{{{OwnerId}}},"is_bot":false,"first_name":"Owner"},"chat_instance":"private","message":{"message_id":5,"date":1,"chat":{"id":{{{OwnerId}}},"type":"private"}},"data":"after-idle"}},
                          {"update_id":2,"message":{"message_id":6,"date":1,"from":{"id":{{{OwnerId}}},"is_bot":false,"first_name":"Owner"},"chat":{"id":{{{OwnerId}}},"type":"private"},"text":"/search out-of-order"}}
                        ]}
                        """);
                case 6:
                    return Response($$$"""
                        {"ok":true,"result":[
                          {"update_id":1,"message":{"message_id":7,"date":1,"from":{"id":{{{OwnerId}}},"is_bot":false,"first_name":"Owner"},"chat":{"id":{{{OwnerId}}},"type":"private"},"text":"/search stale"}}
                        ]}
                        """);
                default:
                    inFlight.TrySetResult();
                    try
                    {
                        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                    }
                    finally
                    {
                        if (cancellationToken.IsCancellationRequested)
                        {
                            canceled.TrySetResult();
                        }
                    }
                    throw new InvalidOperationException("Expected the test to stop the held poll.");
            }
        });
        using var host = CreateHost(transport, Token, OwnerId, logs, handler);
        using var deadline = CreateDeadline();

        await host.StartAsync(deadline.Token);
        await inFlight.Task.WaitAsync(deadline.Token);
        await host.StopAsync(deadline.Token);
        await canceled.Task.WaitAsync(deadline.Token);
        await PollingCompletion(host).WaitAsync(deadline.Token);

        Assert.Equal([3, 6], transport.Notices.Select(TelegramCaptureTests.ReplyTo));
        Assert.All(transport.Notices, notice =>
        {
            Assert.Equal(OwnerId, notice.GetProperty("chat_id").ToString());
            Assert.DoesNotContain(PrivateContent, notice.GetProperty("text").GetString());
        });
        var requests = transport.Requests.ToArray();
        Assert.Equal(7, requests.Length);
        Assert.All(requests, request =>
        {
            Assert.Equal(new Uri($"https://api.telegram.org/bot{Token}/getUpdates"), request.Uri);
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal(25, request.Body.GetProperty("timeout").GetInt32());
            Assert.Equal(20, request.Body.GetProperty("limit").GetInt32());
            Assert.Equal(["message", "callback_query"], request.Body.GetProperty("allowed_updates").EnumerateArray().Select(value => value.GetString()));
        });
        Assert.True(Stopwatch.GetElapsedTime(requests[0].Timestamp, requests[1].Timestamp) >= TimeSpan.FromSeconds(1.8));
        Assert.True(Stopwatch.GetElapsedTime(requests[1].Timestamp, requests[2].Timestamp) >= TimeSpan.FromSeconds(1.8));
        Assert.Equal(16, requests[3].Body.GetProperty("offset").GetInt32());
        Assert.False(requests[4].Body.TryGetProperty("offset", out _));
        Assert.Equal(4, requests[5].Body.GetProperty("offset").GetInt32());
        Assert.False(requests[6].Body.TryGetProperty("offset", out _));
        Assert.Equal([$"/search {PrivateContent}", "owner-action", "after-idle", "/search out-of-order"], handler.Received);
        Assert.Contains(logs.Entries, entry => entry.Contains("handler failed", StringComparison.Ordinal));
        Assert.DoesNotContain(logs.Entries, entry => entry.Contains(Token, StringComparison.Ordinal) ||
            entry.Contains(PrivateContent, StringComparison.Ordinal));
    }

    /// <summary>Builds the production pipeline with an in-process replacement for the network transport.</summary>
    private static IHost CreateHost(PollTransport transport, string? token, string? owner, LogCapture? logs = null,
        RecordingHandler? handler = null, string? apiBaseUrl = null)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TelegramBot:Token"] = token,
            ["TelegramBot:OwnerUserId"] = owner,
            ["TelegramBot:ApiBaseUrl"] = apiBaseUrl,
        });
        if (logs is not null)
        {
            builder.Logging.AddProvider(logs);
        }
        builder.Services.AddTelegramBot();
        builder.Services.RemoveAll<ITelegramUpdateHandler>();
        builder.Services.AddHttpClient(TelegramBotServices.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => transport);
        if (handler is not null)
        {
            builder.Services.AddScoped<ITelegramUpdateHandler>(_ => handler);
        }
        return builder.Build();
    }

    /// <summary>Waits for the hosted worker to finish without giving it permission to keep polling.</summary>
    private static Task PollingCompletion(IHost host) =>
        host.Services.GetServices<IHostedService>().OfType<TelegramPollingWorker>().Single().ExecuteTask!;

    /// <summary>Bounds all test waits and respects test runner cancellation.</summary>
    private static CancellationTokenSource CreateDeadline()
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        return deadline;
    }

    /// <summary>Builds a synthetic Bot API response.</summary>
    private static HttpResponseMessage Response(string json, HttpStatusCode status = HttpStatusCode.OK) => new(status)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json"),
    };

    /// <summary>Records the request received at the transport boundary.</summary>
    private sealed record PollRequest(Uri Uri, HttpMethod Method, JsonElement Body, long Timestamp);

    /// <summary>Provides scripted responses and never opens a socket.</summary>
    private sealed class PollTransport(Func<int, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        private int count;
        public ConcurrentQueue<PollRequest> Requests { get; } = new();
        public ConcurrentQueue<JsonElement> Notices { get; } = new();

        /// <inheritdoc />
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            if (request.RequestUri!.AbsolutePath == $"/bot{Token}/sendMessage")
            {
                Notices.Enqueue(json.RootElement.Clone());
                return Response($$$$"""{"ok":true,"result":{"message_id":100,"date":1,"chat":{"id":{{{{OwnerId}}}},"type":"private"}}}""");
            }
            Requests.Enqueue(new PollRequest(request.RequestUri, request.Method, json.RootElement.Clone(), Stopwatch.GetTimestamp()));
            return await respond(Interlocked.Increment(ref count), cancellationToken);
        }
    }

    /// <summary>Records routed content and fails on owner commands to exercise handler failure isolation.</summary>
    private sealed class RecordingHandler : ITelegramUpdateHandler
    {
        public ConcurrentQueue<string?> Received { get; } = new();

        /// <inheritdoc />
        public Task HandleMessageAsync(Message message, TelegramBotTransport transport, CancellationToken cancellationToken)
        {
            Received.Enqueue(message.Text);
            throw new InvalidOperationException(message.Text);
        }

        /// <inheritdoc />
        public Task HandleCallbackAsync(CallbackQuery callback, TelegramBotTransport transport, CancellationToken cancellationToken)
        {
            Received.Enqueue(callback.Data);
            return Task.CompletedTask;
        }
    }

    /// <summary>Captures both rendered log messages and exception details from the test host.</summary>
    private sealed class LogCapture : ILoggerProvider, ILogger
    {
        public ConcurrentQueue<string> Entries { get; } = new();

        /// <inheritdoc />
        public ILogger CreateLogger(string categoryName) => this;

        /// <inheritdoc />
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        /// <inheritdoc />
        public bool IsEnabled(LogLevel logLevel) => true;

        /// <inheritdoc />
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Entries.Enqueue($"{formatter(state, exception)} {exception}");

        /// <inheritdoc />
        public void Dispose() { }
    }
}
