using Microsoft.AspNetCore.Http.Features;
using Npgsql;
using Violet.Infrastructure.Enrichment;
using Violet.Infrastructure.Persistence.Entities;

namespace Violet.Api;

/// <summary>Streams UUID-only notifications while the browser's original session remains active.</summary>
internal sealed class OwnerEventStream(LibraryEvents events, OwnerAuthStore owner, TimeProvider clock,
    IHostApplicationLifetime lifetime, Session session) : IResult
{
    private static readonly TimeSpan MaxLifetime = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan FrameDeadline = TimeSpan.FromSeconds(5);

    /// <inheritdoc />
    public async Task ExecuteAsync(HttpContext context)
    {
        var remainingSessionLifetime = session.ExpiresAt - clock.GetUtcNow();
        if (remainingSessionLifetime <= TimeSpan.Zero)
        {
            OwnerAuthCookies.Clear(context, OwnerAuthCookies.Session);
            await Results.Unauthorized().ExecuteAsync(context);
            return;
        }
        using var subscription = events.TrySubscribe();
        if (subscription is null)
        {
            await OwnerAuthResponses.TooManyRequests(context, HeartbeatInterval).ExecuteAsync(context);
            return;
        }

        using var streamLifetime = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, lifetime.ApplicationStopping);
        streamLifetime.CancelAfter(remainingSessionLifetime < MaxLifetime ? remainingSessionLifetime : MaxLifetime);
        var response = context.Response;
        response.ContentType = "text/event-stream";
        response.Headers.CacheControl = "no-store, no-transform";
        response.Headers.XContentTypeOptions = "nosniff";
        response.Headers["X-Accel-Buffering"] = "no";
        context.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
        try
        {
            if (!await SendFrameAsync(context, ": connected\n\n", streamLifetime.Token))
            {
                return;
            }
            while (!streamLifetime.IsCancellationRequested)
            {
                var frame = await ReadFrameAsync(subscription, streamLifetime.Token);
                if (!await SendFrameAsync(context, frame, streamLifetime.Token))
                {
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // A disconnected client or a stalled write must not keep a slot occupied.
            context.Abort();
        }
        catch (Exception exception) when (exception is IOException or NpgsqlException)
        {
            context.Abort();
        }
    }

    /// <summary>Waits for an update or writes a keepalive comment for idle connections.</summary>
    private static async Task<string> ReadFrameAsync(LibraryEvents.Subscription subscription, CancellationToken cancellationToken)
    {
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        idle.CancelAfter(HeartbeatInterval);
        try
        {
            var update = await subscription.Reader.ReadAsync(idle.Token);
            return update.ItemId is { } itemId
                ? $"event: {update.Name}\ndata: {{\"itemId\":\"{itemId:D}\"}}\n\n"
                : $"event: {update.Name}\ndata: {{\"assetId\":\"{update.AssetId:D}\"}}\n\n";
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return ": keepalive\n\n";
        }
    }

    /// <summary>Revalidates the session before each frame and bounds stalled database and network I/O.</summary>
    private async Task<bool> SendFrameAsync(HttpContext context, string frame, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(FrameDeadline);
        if (!await owner.IsActiveSessionAsync(session.Id, deadline.Token))
        {
            if (!context.Response.HasStarted)
            {
                OwnerAuthCookies.Clear(context, OwnerAuthCookies.Session);
                context.Response.ContentType = null;
                await Results.Unauthorized().ExecuteAsync(context);
            }
            return false;
        }
        await context.Response.WriteAsync(frame, deadline.Token);
        await context.Response.Body.FlushAsync(deadline.Token);
        return true;
    }
}
