using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Violet.Infrastructure.Authentication;

namespace Violet.Api;

/// <summary>Exposes one-time, operator-authorized owner setup over HTTPS.</summary>
internal static class OwnerBootstrapEndpoints
{
    private const string Route = "/api/auth/setup";
    private const int MaxBodyBytes = 8 * 1024;

    /// <summary>Uses the actual TLS scheme or the scheme received from the explicitly trusted proxy.</summary>
    internal static void MapOwnerBootstrap(this WebApplication app)
    {
        var access = app.Services.GetRequiredService<OwnerBootstrapAccess>();
        if (access.Forwarding is { } forwarding)
        {
            // Forwarded Headers can accept a scheme when a server supplies no peer address. Setup cannot.
            app.UseWhen(context => context.Connection.RemoteIpAddress is not null &&
                    context.Request.Path.StartsWithSegments(Route, StringComparison.OrdinalIgnoreCase),
                branch => branch.UseForwardedHeaders(forwarding));
        }
        app.MapPost(Route, InitializeAsync).WithMetadata(new RequestSizeLimitAttribute(MaxBodyBytes));
    }

    /// <summary>Applies access checks before reading credentials and issues a cookie only after setup commits.</summary>
    private static async Task<IResult> InitializeAsync(HttpContext context, OwnerBootstrapAccess access,
        IConfiguration configuration, OwnerBootstrapService bootstrap)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (access.IsComplete || !access.IsEnabled || !context.Request.IsHttps)
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }
        if (!access.IsAuthorized(context.Request))
        {
            using var failedLease = access.FailedTokenAttempts.AttemptAcquire();
            return failedLease.IsAcquired ? Results.StatusCode(StatusCodes.Status403Forbidden) : OwnerAuthResponses.TooManyRequests(context, failedLease);
        }
        using var attemptLease = access.AuthorizedAttempts.AttemptAcquire();
        if (!attemptLease.IsAcquired)
        {
            return OwnerAuthResponses.TooManyRequests(context, attemptLease);
        }
        using var concurrencyLease = access.ConcurrentAttempts.AttemptAcquire();
        if (!concurrencyLease.IsAcquired)
        {
            return OwnerAuthResponses.TooManyRequests(context, concurrencyLease);
        }
        if (string.IsNullOrWhiteSpace(configuration.GetConnectionString("Violet")))
        {
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        var cancellationToken = deadline.Token;
        try
        {
            if (await bootstrap.IsCompleteAsync(cancellationToken))
            {
                access.MarkComplete();
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }
            var password = (await OwnerAuthEndpoints.ReadJsonAsync<SetupRequest>(context.Request, MaxBodyBytes, cancellationToken)).Password;
            if (!OwnerBootstrapService.IsValidPassword(password))
            {
                return Results.BadRequest();
            }
            var (sessionToken, sessionTokenHash) = OwnerAuthCookies.CreateToken();
            var isInitialized = await bootstrap.TryInitializeAsync(password!, sessionTokenHash, cancellationToken);
            access.MarkComplete();
            if (!isInitialized)
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            OwnerAuthCookies.Append(context, OwnerAuthCookies.Session, sessionToken);
            return Results.NoContent();
        }
        catch (BadHttpRequestException exception)
        {
            return Results.StatusCode(exception.StatusCode);
        }
        catch (JsonException)
        {
            return Results.BadRequest();
        }
        catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested)
        {
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
        catch (Exception exception) when (exception is NpgsqlException or DbUpdateException)
        {
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
    }

    /// <summary>JSON credentials for an interactive setup attempt.</summary>
    private sealed record SetupRequest(string? Password);
}
