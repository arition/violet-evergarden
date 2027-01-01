using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Telegram.Bot.Types;
using Violet.Api;
using Violet.Infrastructure.Persistence;
using Xunit;
using static Violet.Tests.TelegramBotSettingsStoreTests;

namespace Violet.Tests;

/// <summary>Runs the Telegram polling worker against an in-memory HTTP transport and disposable PostgreSQL schemas.</summary>
public sealed class TelegramPollingWorkerTests
{
    private const string OwnerId = "4294967301";
    private const string PrivateContent = "private-content-marker";
    private const string PrivateUpdate = """
        {"ok":true,"result":[{"update_id":42,"message":{"message_id":1,"date":1,"from":{"id":42,"is_bot":false,"first_name":"Sender"},
            "chat":{"id":42,"type":"private"},"text":"/search private"}}]}
        """;

    /// <summary>Incomplete, conflicting, or invalid deployment credentials block all Bot API requests.</summary>
    [Theory]
    [InlineData(Token, OwnerId, true)]
    [InlineData(null, OwnerId)]
    [InlineData(Token, null)]
    [InlineData(Token, "@owner")]
    [InlineData(Token, "0")]
    [InlineData(Token, "-123")]
    [InlineData(Token, "4503599627370496")]
    [InlineData("not-a-token", OwnerId)]
    [InlineData("123456789:", OwnerId)]
    [InlineData("123456789:unsafe/path", OwnerId)]
    public async Task IncompleteOrInvalidConfigurationDoesNotPoll(string? token, string? owner, bool hasConflictingKeys = false)
    {
        using var transport = new PollTransport((_, _) => Task.FromResult(CreateJsonResponse("""{"ok":true,"result":[]}""")));
        using var keys = hasConflictingKeys ? new OwnerAuthTestHost.KeyDirectory() : null;
        using var host = CreateHost(transport, token, owner, keyDirectory: keys?.Path);
        using var deadline = CreateDeadline();

        await host.StartAsync(deadline.Token);
        await GetPollingTask(host).WaitAsync(deadline.Token);
        await host.StopAsync(deadline.Token);

        Assert.Equal(TelegramBotStatus.Blocked, host.Services.GetRequiredService<TelegramBotRuntime>().Status);
        Assert.Empty(transport.SetupRequests);
        Assert.Empty(transport.PollRequests);
    }

    /// <summary>The configured origin receives all requests, and failed username or command-menu calls do not stop polling.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConfiguredApiBaseUrlReceivesPolls(bool failSetupRequests)
    {
        var logs = new LogCapture();
        using var transport = new PollTransport((_, cancellationToken) => HoldPollAsync(cancellationToken))
        {
            FailSetupRequests = failSetupRequests,
        };
        using var host = CreateHost(transport, Token, OwnerId, logs, apiBaseUrl: "http://bot-api.test:8081");
        using var deadline = CreateDeadline();

        await host.StartAsync(deadline.Token);
        await WaitUntilAsync(() => !transport.PollRequests.IsEmpty, deadline.Token);

        var request = Assert.Single(transport.PollRequests);
        Assert.Equal(new Uri($"http://bot-api.test:8081/bot{Token}/getUpdates"), request.Uri);
        Assert.Equal([new Uri($"http://bot-api.test:8081/bot{Token}/getMe"), new Uri($"http://bot-api.test:8081/bot{Token}/setMyCommands")],
            transport.SetupRequests);
        Assert.Equal(["search", "similar", "help"],
            Assert.Single(transport.CommandMenus).EnumerateArray().Select(command => command.GetProperty("command").GetString()));
        var view = await ReadViewAsync(host, deadline.Token);
        Assert.Equal(failSetupRequests ? null : "example_bot", view.BotUsername);
        Assert.Equal(TelegramBotStatus.Running, view.Status);
        Assert.DoesNotContain(logs.Entries, entry => entry.Contains(Token, StringComparison.Ordinal) ||
            entry.Contains(PrivateContent, StringComparison.Ordinal));
        await host.StopAsync(deadline.Token);
        await GetPollingTask(host).WaitAsync(deadline.Token);
    }

    /// <summary>A Bot API base URL that is not a plain HTTP(S) origin leaves polling blocked without a network attempt.</summary>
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
        using var transport = new PollTransport((_, _) => Task.FromResult(CreateJsonResponse("""{"ok":true,"result":[]}""")));
        using var host = CreateHost(transport, Token, OwnerId, logs, apiBaseUrl: apiBaseUrl);
        using var deadline = CreateDeadline();

        await host.StartAsync(deadline.Token);
        await GetPollingTask(host).WaitAsync(deadline.Token);
        await host.StopAsync(deadline.Token);

        Assert.Equal(TelegramBotStatus.Blocked, host.Services.GetRequiredService<TelegramBotRuntime>().Status);
        Assert.Empty(transport.SetupRequests);
        Assert.Empty(transport.PollRequests);
        Assert.Contains(logs.Entries, entry => entry.Contains("TelegramBot:ApiBaseUrl", StringComparison.Ordinal));
    }

    /// <summary>Stops on rejected credentials and never logs the token or Telegram error payload.</summary>
    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task RejectedCredentialsStopPollingWithoutLoggingSensitiveValues(HttpStatusCode status)
    {
        var logs = new LogCapture();
        using var transport = new PollTransport((_, _) => Task.FromResult(CreateRejectedTokenResponse(status)));
        using var host = CreateHost(transport, Token, OwnerId, logs);
        using var deadline = CreateDeadline();

        await host.StartAsync(deadline.Token);
        await GetPollingTask(host).WaitAsync(deadline.Token);
        await host.StopAsync(deadline.Token);

        Assert.Single(transport.PollRequests);
        Assert.Single(transport.CommandMenus);
        var view = await ReadViewAsync(host, deadline.Token);
        Assert.Equal(TelegramBotStatus.AuthError, view.Status);
        Assert.Equal("example_bot", view.BotUsername);
        Assert.Contains(logs.Entries, entry => entry.Contains("Polling stopped", StringComparison.Ordinal));
        Assert.DoesNotContain(logs.Entries, entry => entry.Contains(Token, StringComparison.Ordinal) ||
            entry.Contains(PrivateContent, StringComparison.Ordinal));
    }

    /// <summary>Saving a token starts polling, and rotating or removing it cancels the active long poll before the HTTP timeout.</summary>
    [Fact]
    public async Task OwnerSaveRotationAndRemovalInterruptLongPolls()
    {
        await using var fixture = await OwnerPollingHost.CreateAsync((request, cancellationToken) => request == 1
            ? Task.FromResult(CreateJsonResponse(PrivateUpdate))
            : HoldPollAsync(cancellationToken));
        using var deadline = CreateDeadline();
        var cancellationToken = deadline.Token;

        await fixture.Host.StartAsync(cancellationToken);
        Assert.Equal(TelegramBotStatus.Off, (await fixture.Store.ReadViewAsync(cancellationToken)).Status);
        Assert.Empty(fixture.Transport.PollRequests);

        await fixture.Store.SaveTokenAsync(Token, cancellationToken);
        await WaitUntilAsync(() => fixture.Transport.PollRequests.Count >= 2, cancellationToken);
        Assert.Equal(TelegramBotStatus.AwaitingPairing, fixture.Runtime.Status);
        var unpairedPoll = fixture.Transport.PollRequests.Last();
        Assert.Equal(new Uri($"https://api.telegram.org/bot{Token}/getUpdates"), unpairedPoll.Uri);
        Assert.Equal(43, unpairedPoll.Body.GetProperty("offset").GetInt32());
        Assert.Empty(fixture.Handler.Received);
        Assert.Empty(fixture.Transport.Notices);

        await fixture.Store.SaveTokenAsync(RotatedToken, cancellationToken);
        Assert.True(unpairedPoll.Cancellation.IsCancellationRequested);
        await WaitUntilAsync(() => fixture.Transport.PollRequests.Count >= 3, cancellationToken);
        var rotatedPoll = fixture.Transport.PollRequests.Last();
        Assert.Equal(new Uri($"https://api.telegram.org/bot{RotatedToken}/getUpdates"), rotatedPoll.Uri);
        Assert.Equal(2, fixture.Transport.CommandMenus.Count);

        await fixture.Store.RemoveTokenAsync(cancellationToken);
        Assert.True(rotatedPoll.Cancellation.IsCancellationRequested);
        await WaitUntilAsync(() => fixture.Runtime.Status == TelegramBotStatus.Off, cancellationToken);
        Assert.Equal(TelegramBotStatus.Off, (await fixture.Store.ReadViewAsync(cancellationToken)).Status);
        await fixture.StopAsync(cancellationToken);
        Assert.Equal(3, fixture.Transport.PollRequests.Count);
    }

    /// <summary>Pauses polling for a rejected token revision and clears the error once the owner rotates the token.</summary>
    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task OwnerAuthErrorPausesUntilRotation(HttpStatusCode status)
    {
        await using var fixture = await OwnerPollingHost.CreateAsync((request, cancellationToken) => request == 1
            ? Task.FromResult(CreateRejectedTokenResponse(status))
            : HoldPollAsync(cancellationToken));
        using var deadline = CreateDeadline();
        var cancellationToken = deadline.Token;

        await fixture.Store.SaveTokenAsync(Token, cancellationToken);
        await fixture.Host.StartAsync(cancellationToken);
        await WaitUntilAsync(() => fixture.Runtime.Status == TelegramBotStatus.AuthError, cancellationToken);
        Assert.Equal(TelegramBotStatus.AuthError, (await fixture.Store.ReadViewAsync(cancellationToken)).Status);

        // Let the periodic database check run without changing the rejected revision.
        await Task.Delay(TimeSpan.FromSeconds(2.2), cancellationToken);
        Assert.Single(fixture.Transport.PollRequests);
        Assert.Single(fixture.Transport.CommandMenus);

        await fixture.Store.SaveTokenAsync(RotatedToken, cancellationToken);
        Assert.Equal(TelegramBotStatus.AwaitingPairing, (await fixture.Store.ReadViewAsync(cancellationToken)).Status);
        await WaitUntilAsync(() => fixture.Transport.PollRequests.Count >= 2, cancellationToken);
        Assert.Equal(new Uri($"https://api.telegram.org/bot{RotatedToken}/getUpdates"), fixture.Transport.PollRequests.Last().Uri);
        Assert.Equal(TelegramBotStatus.AwaitingPairing, fixture.Runtime.Status);
        await fixture.StopAsync(cancellationToken);
    }

    /// <summary>Pairing consumes the challenge and authorizes only the newly paired sender for the rest of the batch.</summary>
    [Theory]
    [InlineData("/start", "violet_owner", "Ada", "Lovelace", "@violet_owner")]
    [InlineData("/start@Example_Bot", null, "Ada", "Lovelace", "Ada Lovelace")]
    [InlineData("/start", " ", "\u202E", null, "Telegram user 4294967301")]
    public async Task PrivateStartPairsOwnerAndDispatchesLaterUpdates(string command, string? username, string firstName,
        string? lastName, string expectedLabel)
    {
        await using var fixture = await OwnerPollingHost.CreateAsync();
        using var deadline = CreateDeadline();
        var cancellationToken = deadline.Token;
        await fixture.Store.SaveTokenAsync(Token, cancellationToken);
        var challenge = await fixture.Store.StartPairingAsync(cancellationToken);
        fixture.EnqueueBatch([
            new
            {
                update_id = 1,
                message = new
                {
                    message_id = 11,
                    date = 1,
                    from = new { id = TelegramCaptureTests.OwnerId, is_bot = false, first_name = firstName, last_name = lastName, username },
                    chat = new { id = TelegramCaptureTests.OwnerId, type = "private" },
                    text = $"{command} {challenge.Code}",
                },
            },
            TelegramCaptureTests.Message(2, new { text = "/search stranger" }, TelegramCaptureTests.OtherId, TelegramCaptureTests.OtherId),
            TelegramCaptureTests.Message(3, new { text = "/search paired" }),
        ]);

        await fixture.Host.StartAsync(cancellationToken);
        await WaitUntilAsync(() => fixture.Transport.PollRequests.Count >= 2, cancellationToken);

        var snapshot = await fixture.Store.ReadAsync(cancellationToken);
        Assert.Equal(TelegramCaptureTests.OwnerId, snapshot.OwnerUserId);
        Assert.Equal(expectedLabel, snapshot.View.OwnerDisplayName);
        Assert.NotNull(snapshot.View.OwnerPairedAt);
        Assert.Null(snapshot.View.PairingExpiresAt);
        Assert.Equal(TelegramBotStatus.Running, fixture.Runtime.Status);
        Assert.Equal(TelegramBotStatus.Running, (await fixture.Store.ReadViewAsync(cancellationToken)).Status);
        var confirmation = Assert.Single(fixture.Transport.Notices, notice => TelegramCaptureTests.ReplyTo(notice) == 11);
        Assert.Equal(TelegramCaptureTests.OwnerId, confirmation.GetProperty("chat_id").GetInt64());
        var text = confirmation.GetProperty("text").GetString();
        Assert.Contains("Paired with Violet", text);
        Assert.Contains("Vault", text);
        Assert.Contains("/search", text);
        Assert.Contains("/similar", text);
        Assert.Contains("/help", text);
        Assert.DoesNotContain(challenge.Code, text);
        Assert.DoesNotContain(fixture.Logs.Entries, entry => entry.Contains(challenge.Code, StringComparison.Ordinal));
        Assert.Equal(["/search paired"], fixture.Handler.Received);
        Assert.Equal(4, fixture.Transport.PollRequests.Last().Body.GetProperty("offset").GetInt32());
        await fixture.StopAsync(cancellationToken);
    }

    /// <summary>Rejected senders, non-private chats, malformed commands, and expired codes are acknowledged without replying or binding.</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnpairedPollSilentlyAcknowledgesRejectedStarts(bool isExpired)
    {
        var clock = new OwnerAuthTestHost.AuthClock();
        await using var fixture = await OwnerPollingHost.CreateAsync(clock: clock);
        using var deadline = CreateDeadline();
        var cancellationToken = deadline.Token;
        await fixture.Store.SaveTokenAsync(Token, cancellationToken);
        var challenge = await fixture.Store.StartPairingAsync(cancellationToken);
        object[] updates;
        if (isExpired)
        {
            clock.Advance(TimeSpan.FromMinutes(5));
            updates = [TelegramCaptureTests.Message(1, new { text = $"/start {challenge.Code}" })];
        }
        else
        {
            updates = CreateRejectedStartUpdates(challenge.Code);
        }
        fixture.EnqueueBatch(updates);

        await fixture.Host.StartAsync(cancellationToken);
        await WaitUntilAsync(() => fixture.Transport.PollRequests.Count >= 2, cancellationToken);

        var snapshot = await fixture.Store.ReadAsync(cancellationToken);
        Assert.Null(snapshot.OwnerUserId);
        Assert.Equal(!isExpired, snapshot.View.PairingExpiresAt.HasValue);
        Assert.Equal(TelegramBotStatus.AwaitingPairing, fixture.Runtime.Status);
        Assert.Empty(fixture.Transport.Notices);
        Assert.Empty(fixture.Handler.Received);
        Assert.Equal(updates.Length + 1, fixture.Transport.PollRequests.Last().Body.GetProperty("offset").GetInt32());
        await fixture.StopAsync(cancellationToken);
    }

    /// <summary>A challenge created during an older poll stays usable when Telegram redelivers the unacknowledged update.</summary>
    [Fact]
    public async Task PairingFromAnotherProcessReloadsBeforeAcknowledgingStart()
    {
        var batch = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var fixture = await OwnerPollingHost.CreateAsync(async (request, cancellationToken) => request <= 2
            ? CreateJsonResponse(await batch.Task.WaitAsync(cancellationToken))
            : await HoldPollAsync(cancellationToken));
        using var deadline = CreateDeadline();
        var cancellationToken = deadline.Token;
        await fixture.Store.SaveTokenAsync(Token, cancellationToken);
        await fixture.Host.StartAsync(cancellationToken);
        await WaitUntilAsync(() => !fixture.Transport.PollRequests.IsEmpty, cancellationToken);

        using var replica = fixture.CreateReplica();
        using var scope = replica.Services.CreateScope();
        var challenge = await scope.ServiceProvider.GetRequiredService<TelegramBotSettingsStore>().StartPairingAsync(cancellationToken);
        var startUpdate = TelegramCaptureTests.Message(1, new { text = $"/start {challenge.Code}" });
        batch.SetResult(JsonSerializer.Serialize(new { ok = true, result = new[] { startUpdate } }));
        await WaitUntilAsync(() => fixture.Transport.PollRequests.Count >= 3, cancellationToken);

        var polls = fixture.Transport.PollRequests.ToArray();
        Assert.False(polls[1].Body.TryGetProperty("offset", out _));
        Assert.Equal(2, polls[2].Body.GetProperty("offset").GetInt32());
        Assert.Equal(TelegramCaptureTests.OwnerId, (await fixture.Store.ReadAsync(cancellationToken)).OwnerUserId);
        Assert.Single(fixture.Transport.Notices);
        Assert.Empty(fixture.Handler.Received);
        await fixture.StopAsync(cancellationToken);
    }

    /// <summary>Pairing and unpairing reload the active session, including updates committed by another process.</summary>
    [Fact]
    public async Task PairingAndExternalUnpairReloadTheOwner()
    {
        await using var fixture = await OwnerPollingHost.CreateAsync((request, cancellationToken) => request == 2
            ? Task.FromResult(CreateJsonResponse(PrivateUpdate))
            : HoldPollAsync(cancellationToken));
        using var deadline = CreateDeadline();
        var cancellationToken = deadline.Token;

        await fixture.Store.SaveTokenAsync(Token, cancellationToken);
        var challenge = await fixture.Store.StartPairingAsync(cancellationToken);
        await fixture.Host.StartAsync(cancellationToken);
        await WaitUntilAsync(() => !fixture.Transport.PollRequests.IsEmpty, cancellationToken);
        var unpairedPoll = Assert.Single(fixture.Transport.PollRequests);

        Assert.True(await fixture.Store.TryConsumePairingAsync(challenge.Code, 42, "@owner", cancellationToken));
        Assert.True(unpairedPoll.Cancellation.IsCancellationRequested);
        await WaitUntilAsync(() => fixture.Transport.PollRequests.Count >= 3, cancellationToken);
        Assert.Equal(TelegramBotStatus.Running, fixture.Runtime.Status);
        Assert.Equal("/search private", Assert.Single(fixture.Handler.Received));
        var pairedPoll = fixture.Transport.PollRequests.Last();

        using var replica = fixture.CreateReplica();
        using var replicaScope = replica.Services.CreateScope();
        await replicaScope.ServiceProvider.GetRequiredService<TelegramBotSettingsStore>().UnpairOwnerAsync(cancellationToken);
        await WaitUntilAsync(() => fixture.Transport.PollRequests.Count >= 4, cancellationToken);
        Assert.True(pairedPoll.Cancellation.IsCancellationRequested);
        Assert.Equal(TelegramBotStatus.AwaitingPairing, fixture.Runtime.Status);
        await fixture.StopAsync(cancellationToken);
    }

    /// <summary>Removing persisted key files blocks an active session without logging credentials or stopping the host.</summary>
    [Fact]
    public async Task MissingKeysInterruptPollingAndAllowRemoval()
    {
        await using var fixture = await OwnerPollingHost.CreateAsync();
        using var deadline = CreateDeadline();
        var cancellationToken = deadline.Token;

        await fixture.Store.SaveTokenAsync(Token, cancellationToken);
        await fixture.Host.StartAsync(cancellationToken);
        await WaitUntilAsync(() => !fixture.Transport.PollRequests.IsEmpty, cancellationToken);
        foreach (var file in Directory.GetFiles(fixture.KeyDirectory, "key-*.xml"))
        {
            File.Delete(file);
        }

        await WaitUntilAsync(() => fixture.Runtime.Status == TelegramBotStatus.Blocked, cancellationToken);
        Assert.True(Assert.Single(fixture.Transport.PollRequests).Cancellation.IsCancellationRequested);
        Assert.Equal(TelegramBotStatus.Blocked, (await fixture.Store.ReadViewAsync(cancellationToken)).Status);
        Assert.Contains(fixture.Logs.Entries, entry => entry.Contains("could not be decrypted", StringComparison.Ordinal));
        Assert.DoesNotContain(fixture.Logs.Entries, entry => entry.Contains(Token, StringComparison.Ordinal));

        await fixture.Store.RemoveTokenAsync(cancellationToken);
        await WaitUntilAsync(() => fixture.Runtime.Status == TelegramBotStatus.Off, cancellationToken);
        await fixture.StopAsync(cancellationToken);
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
                    return CreateJsonResponse($$$"""
                        {"ok":false,"error_code":429,"description":"{{{Token}}} {{{PrivateContent}}}","parameters":{"retry_after":2}}
                        """, HttpStatusCode.TooManyRequests);
                case 2:
                    throw new HttpRequestException($"Synthetic connection failure: {Token} {PrivateContent}");
                case 3:
                    return CreateJsonResponse($$$"""
                        {"ok":true,"result":[
                          {"update_id":11,"message":{"message_id":1,"date":1,"from":{"id":9,"is_bot":false,"first_name":"Other"},"chat":{"id":9,"type":"private"},"text":"/search {{{PrivateContent}}}"}},
                          {"update_id":12,"message":{"message_id":2,"date":1,"from":{"id":9,"is_bot":false,"first_name":"Other"},"chat":{"id":9,"type":"private"},"text":"https://example.org/{{{PrivateContent}}}"}},
                          {"update_id":13,"message":{"message_id":3,"date":1,"from":{"id":{{{OwnerId}}},"is_bot":false,"first_name":"Owner"},"chat":{"id":{{{OwnerId}}},"type":"private"},"text":"/search {{{PrivateContent}}}"}},
                          {"update_id":14,"callback_query":{"id":"button","from":{"id":{{{OwnerId}}},"is_bot":false,"first_name":"Owner"},"chat_instance":"private","message":{"message_id":4,"date":1,"chat":{"id":{{{OwnerId}}},"type":"private"}},"data":"owner-action"}},
                          {"update_id":15,"callback_query":{"id":"wrong-sender","from":{"id":9,"is_bot":false,"first_name":"Other"},"chat_instance":"private","message":{"message_id":4,"date":1,"chat":{"id":{{{OwnerId}}},"type":"private"}},"data":"delete"}}
                        ]}
                        """);
                case 4:
                    return CreateJsonResponse("""{"ok":true,"result":[]}""");
                case 5:
                    return CreateJsonResponse($$$"""
                        {"ok":true,"result":[
                          {"update_id":3,"callback_query":{"id":"button-after-idle","from":{"id":{{{OwnerId}}},"is_bot":false,"first_name":"Owner"},"chat_instance":"private","message":{"message_id":5,"date":1,"chat":{"id":{{{OwnerId}}},"type":"private"}},"data":"after-idle"}},
                          {"update_id":2,"message":{"message_id":6,"date":1,"from":{"id":{{{OwnerId}}},"is_bot":false,"first_name":"Owner"},"chat":{"id":{{{OwnerId}}},"type":"private"},"text":"/search out-of-order"}}
                        ]}
                        """);
                case 6:
                    return CreateJsonResponse($$$"""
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
        await GetPollingTask(host).WaitAsync(deadline.Token);

        Assert.Equal([3, 6], transport.Notices.Select(TelegramCaptureTests.ReplyTo));
        Assert.All(transport.Notices, notice =>
        {
            Assert.Equal(OwnerId, notice.GetProperty("chat_id").ToString());
            Assert.DoesNotContain(PrivateContent, notice.GetProperty("text").GetString());
        });
        var requests = transport.PollRequests.ToArray();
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

    /// <summary>Builds the production Telegram polling pipeline with an in-process HTTP transport replacement.</summary>
    private static IHost CreateHost(PollTransport transport, string? token, string? owner, LogCapture? logs = null,
        RecordingHandler? handler = null, string? apiBaseUrl = null, OwnerBootstrapTestDatabase? database = null, string? keyDirectory = null,
        TimeProvider? clock = null)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TelegramBot:Token"] = token,
            ["TelegramBot:OwnerUserId"] = owner,
            ["TelegramBot:ApiBaseUrl"] = apiBaseUrl,
            ["TelegramBot:OwnerSettings:KeyDirectory"] = keyDirectory,
        });
        if (logs is not null)
        {
            builder.Logging.AddProvider(logs);
        }
        builder.Services.AddSingleton(clock ?? TimeProvider.System);
        builder.Services.AddSingleton<SignedResourceLinks>();
        builder.Services.AddScoped(_ => database?.CreateContext() ?? new VioletDbContext(new DbContextOptions<VioletDbContext>()));
        builder.Services.AddTelegramBot();
        builder.Services.RemoveAll<ITelegramUpdateHandler>();
        builder.Services.AddHttpClient(TelegramBotServices.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => transport);
        if (handler is not null)
        {
            builder.Services.AddScoped<ITelegramUpdateHandler>(_ => handler);
        }
        return builder.Build();
    }

    /// <summary>Reads the public Telegram bot settings view from a fresh DI scope on the host.</summary>
    private static async Task<TelegramBotSettingsView> ReadViewAsync(IHost host, CancellationToken cancellationToken)
    {
        await using var scope = host.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<TelegramBotSettingsStore>().ReadViewAsync(cancellationToken);
    }

    /// <summary>Returns the background worker's execution task without triggering host shutdown.</summary>
    private static Task GetPollingTask(IHost host) =>
        host.Services.GetServices<IHostedService>().OfType<TelegramPollingWorker>().Single().ExecuteTask!;

    /// <summary>Bounds test waits while honoring test runner cancellation.</summary>
    private static CancellationTokenSource CreateDeadline()
    {
        var deadline = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        return deadline;
    }

    /// <summary>Holds a long poll open until the worker cancels it.</summary>
    private static async Task<HttpResponseMessage> HoldPollAsync(CancellationToken cancellationToken)
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        throw new InvalidOperationException("Expected the worker to cancel the held poll.");
    }

    /// <summary>Polls a condition within the test deadline until it becomes true.</summary>
    private static async Task WaitUntilAsync(Func<bool> condition, CancellationToken cancellationToken)
    {
        while (!condition())
        {
            await Task.Delay(TimeSpan.FromMilliseconds(20), cancellationToken);
        }
    }

    /// <summary>Builds a rejected-credential response using Telegram's JSON envelope for 401 and a bare status for 404.</summary>
    private static HttpResponseMessage CreateRejectedTokenResponse(HttpStatusCode status) => status == HttpStatusCode.NotFound
        ? new HttpResponseMessage(status)
        : CreateJsonResponse($$$"""{"ok":false,"error_code":401,"description":"{{{Token}}} {{{PrivateContent}}}"}""", status);

    /// <summary>Builds a synthetic JSON HTTP response from the Bot API.</summary>
    private static HttpResponseMessage CreateJsonResponse(string json, HttpStatusCode status = HttpStatusCode.OK) => new(status)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json"),
    };

    /// <summary>Builds non-matching, bot, group, channel, business, direct-message, and callback updates carrying a live code.</summary>
    private static object[] CreateRejectedStartUpdates(string code)
    {
        var text = $"/start {code}";
        var bot = new { id = TelegramCaptureTests.OwnerId, is_bot = true, first_name = "Bot" };
        var chat = new { id = TelegramCaptureTests.OwnerId, type = "private" };
        var sender = new { id = TelegramCaptureTests.OwnerId, is_bot = false, first_name = "Sender" };
        var directChat = new { chat.id, chat.type, is_direct_messages = true };
        return
        [
            TelegramCaptureTests.Message(1, new { text = $"/start {AuthTokens.Create().Token}" }),
            TelegramCaptureTests.Message(2, new { text }, chatType: "group"),
            new { update_id = 3, message = new { message_id = 3, date = 1, from = bot, chat, text } },
            TelegramCaptureTests.Message(4, new { text }, chatId: TelegramCaptureTests.OtherId),
            TelegramCaptureTests.Message(5, new { text, sender_chat = chat }),
            TelegramCaptureTests.Message(6, new { text, sender_business_bot = bot }),
            TelegramCaptureTests.Message(7, new { text, business_connection_id = "business" }),
            TelegramCaptureTests.Message(8, new { text, guest_query_id = "guest" }),
            TelegramCaptureTests.Message(9, new { text = $"/start@other_bot {code}" }),
            TelegramCaptureTests.Message(10, new { text = $"{text} extra" }),
            TelegramCaptureTests.Message(11, new { caption = text }),
            TelegramCaptureTests.Message(12, new { text }, chatType: "channel"),
            TelegramCaptureTests.Message(13, new { text }, sender: 0, chatId: 0),
            new { update_id = 14, message = new { message_id = 14, date = 1, from = sender, chat = directChat, text } },
            new { update_id = 15, callback_query = new { id = "button", from = sender, chat_instance = "private", data = text } },
            TelegramCaptureTests.Message(16, new { text = "/start" }),
            TelegramCaptureTests.Message(17, new { text = "/start " }),
        ];
    }

    /// <summary>Hosts the polling worker in owner mode against an isolated PostgreSQL schema, key directory, and fake Bot API.</summary>
    private sealed class OwnerPollingHost(OwnerBootstrapTestDatabase database, OwnerAuthTestHost.KeyDirectory keys,
        PollTransport transport, IHost host, IServiceScope scope, LogCapture logs, RecordingHandler handler,
        ConcurrentQueue<string> batches) : IAsyncDisposable
    {
        private bool isStopped;

        public string KeyDirectory => keys.Path;
        public PollTransport Transport { get; } = transport;
        public IHost Host { get; } = host;
        public TelegramBotSettingsStore Store => scope.ServiceProvider.GetRequiredService<TelegramBotSettingsStore>();
        public TelegramBotRuntime Runtime => Host.Services.GetRequiredService<TelegramBotRuntime>();
        public LogCapture Logs { get; } = logs;
        public RecordingHandler Handler { get; } = handler;

        /// <summary>Queues one <c>getUpdates</c> batch to be returned before holding subsequent polls open.</summary>
        public void EnqueueBatch(IEnumerable<object> updates) =>
            batches.Enqueue(JsonSerializer.Serialize(new { ok = true, result = updates }));

        /// <summary>Creates the isolated schema, key ring, transport, and host without starting background services yet.</summary>
        public static async Task<OwnerPollingHost> CreateAsync(
            Func<int, CancellationToken, Task<HttpResponseMessage>>? respond = null, TimeProvider? clock = null)
        {
            var database = await OwnerBootstrapTestDatabase.CreateAsync();
            var keys = new OwnerAuthTestHost.KeyDirectory();
            var logs = new LogCapture();
            var handler = new RecordingHandler();
            var batches = new ConcurrentQueue<string>();
            var transport = new PollTransport(respond ?? ((_, cancellationToken) => batches.TryDequeue(out var json)
                ? Task.FromResult(CreateJsonResponse(json))
                : HoldPollAsync(cancellationToken)));
            IHost? host = null;
            IServiceScope? scope = null;
            try
            {
                host = CreateHost(transport, token: null, owner: null, logs, handler, database: database, keyDirectory: keys.Path, clock: clock);
                scope = host.Services.CreateScope();
                return new OwnerPollingHost(database, keys, transport, host, scope, logs, handler, batches);
            }
            catch
            {
                scope?.Dispose();
                host?.Dispose();
                transport.Dispose();
                keys.Dispose();
                await database.DisposeAsync();
                throw;
            }
        }

        /// <summary>Builds an unstarted host sharing the same database and key directory to simulate an external process.</summary>
        public IHost CreateReplica() =>
            CreateHost(Transport, token: null, owner: null, database: database, keyDirectory: KeyDirectory);

        /// <summary>Stops the hosted worker once within the supplied deadline.</summary>
        public async Task StopAsync(CancellationToken cancellationToken)
        {
            if (!isStopped)
            {
                isStopped = true;
                await Host.StopAsync(cancellationToken);
            }
        }

        /// <inheritdoc />
        public async ValueTask DisposeAsync()
        {
            try
            {
                using var stopDeadline = CreateDeadline();
                await StopAsync(stopDeadline.Token);
            }
            finally
            {
                scope.Dispose();
                Host.Dispose();
                Transport.Dispose();
                keys.Dispose();
                await database.DisposeAsync();
            }
        }
    }

    /// <summary>Records a <c>getUpdates</c> request received at the HTTP transport boundary.</summary>
    private sealed record PollRequest(Uri Uri, HttpMethod Method, JsonElement Body, long Timestamp, CancellationToken Cancellation);

    /// <summary>Provides scripted Bot API responses in memory without opening a network socket.</summary>
    private sealed class PollTransport(Func<int, CancellationToken, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        private readonly HttpMessageInvoker botApi = new(new FakeBotApi());
        private int pollCount;

        public bool FailSetupRequests { get; init; }
        public ConcurrentQueue<Uri> SetupRequests { get; } = new();
        public ConcurrentQueue<JsonElement> CommandMenus { get; } = new();
        public ConcurrentQueue<PollRequest> PollRequests { get; } = new();
        public ConcurrentQueue<JsonElement> Notices { get; } = new();

        /// <inheritdoc />
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var uri = request.RequestUri!;
            if (uri.Segments[^1] is "getMe" or "getWebhookInfo")
            {
                SetupRequests.Enqueue(uri);
                return FailSetupRequests
                    ? CreateRejectedTokenResponse(HttpStatusCode.Unauthorized)
                    : await botApi.SendAsync(request, cancellationToken);
            }
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            if (uri.Segments[^1] == "setMyCommands")
            {
                SetupRequests.Enqueue(uri);
                CommandMenus.Enqueue(json.RootElement.GetProperty("commands").Clone());
                return FailSetupRequests
                    ? CreateRejectedTokenResponse(HttpStatusCode.Unauthorized)
                    : CreateJsonResponse("""{"ok":true,"result":true}""");
            }
            if (uri.Segments[^1] == "sendMessage")
            {
                Notices.Enqueue(json.RootElement.Clone());
                return CreateJsonResponse($$$$"""{"ok":true,"result":{"message_id":100,"date":1,"chat":{"id":{{{{OwnerId}}}},"type":"private"}}}""");
            }
            PollRequests.Enqueue(new PollRequest(uri, request.Method, json.RootElement.Clone(), Stopwatch.GetTimestamp(), cancellationToken));
            return await respond(Interlocked.Increment(ref pollCount), cancellationToken);
        }

        /// <inheritdoc />
        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                botApi.Dispose();
            }
            base.Dispose(disposing);
        }
    }

    /// <summary>Records routed content and throws on owner messages to verify handler failure isolation.</summary>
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

    /// <summary>Captures rendered log messages and exception details from the test host.</summary>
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
