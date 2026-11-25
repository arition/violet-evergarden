using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Violet.Infrastructure.Authentication;

namespace Violet.Api;

/// <summary>Exposes one-time, operator-authorized owner setup over HTTPS.</summary>
internal static class OwnerBootstrapEndpoints
{
    private const string Route = "/api/auth/setup";
    private const string SessionCookie = "__Host-violet_session";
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
            return failedLease.IsAcquired ? Results.StatusCode(StatusCodes.Status403Forbidden) : TooManyRequests(context, failedLease);
        }
        using var attemptLease = access.AuthorizedAttempts.AttemptAcquire();
        if (!attemptLease.IsAcquired)
        {
            return TooManyRequests(context, attemptLease);
        }
        using var concurrencyLease = access.ConcurrentAttempts.AttemptAcquire();
        if (!concurrencyLease.IsAcquired)
        {
            return TooManyRequests(context, concurrencyLease);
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
            if (context.Request.ContentLength > MaxBodyBytes)
            {
                return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
            }
            if (!context.Request.HasJsonContentType())
            {
                return Results.StatusCode(StatusCodes.Status415UnsupportedMediaType);
            }

            var password = await ReadPasswordAsync(context.Request, cancellationToken);
            if (!OwnerBootstrapService.IsValidPassword(password))
            {
                return Results.BadRequest();
            }
            var (sessionToken, sessionTokenHash) = CreateSessionToken();
            var isInitialized = await bootstrap.TryInitializeAsync(password!, sessionTokenHash, cancellationToken);
            access.MarkComplete();
            if (!isInitialized)
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            context.Response.Cookies.Append(SessionCookie, sessionToken, new CookieOptions
            {
                HttpOnly = true,
                SameSite = SameSiteMode.Lax,
                Secure = true,
                Path = "/",
            });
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

    /// <summary>Enforces the body bound even for transfers without a Content-Length header.</summary>
    private static async Task<string?> ReadPasswordAsync(HttpRequest request, CancellationToken cancellationToken)
    {
        var buffer = new byte[MaxBodyBytes + 1];
        try
        {
            var count = await request.Body.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken: cancellationToken);
            if (count > MaxBodyBytes)
            {
                throw new BadHttpRequestException("Owner setup request exceeds the body limit.", StatusCodes.Status413PayloadTooLarge);
            }
            return JsonSerializer.Deserialize<SetupRequest>(buffer.AsSpan(0, count), JsonSerializerOptions.Web)?.Password;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buffer);
        }
    }

    /// <summary>Creates an opaque cookie value and the digest recorded by the server.</summary>
    private static (string Token, byte[] Hash) CreateSessionToken()
    {
        Span<byte> randomBytes = stackalloc byte[32];
        Span<byte> cookieBytes = stackalloc byte[WebEncoders.GetArraySizeRequiredToEncode(randomBytes.Length)];
        try
        {
            RandomNumberGenerator.Fill(randomBytes);
            var token = WebEncoders.Base64UrlEncode(randomBytes);
            var byteCount = Encoding.ASCII.GetBytes(token, cookieBytes);
            return (token, SHA256.HashData(cookieBytes[..byteCount]));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(randomBytes);
            CryptographicOperations.ZeroMemory(cookieBytes);
        }
    }

    /// <summary>Returns rate-limit status without including request information.</summary>
    private static IResult TooManyRequests(HttpContext context, RateLimitLease lease)
    {
        var retryAfterSeconds = lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter)
            ? Math.Max(1, Math.Ceiling(retryAfter.TotalSeconds))
            : 1;
        context.Response.Headers.RetryAfter = retryAfterSeconds.ToString(CultureInfo.InvariantCulture);
        return Results.StatusCode(StatusCodes.Status429TooManyRequests);
    }

    /// <summary>JSON credentials for an interactive setup attempt.</summary>
    private sealed record SetupRequest(string? Password);
}
