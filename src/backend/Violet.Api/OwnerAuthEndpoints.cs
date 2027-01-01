using System.Security.Cryptography;
using System.Text.Json;
using Fido2NetLib;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Violet.Api;

/// <summary>Maps browser authentication without exposing other API routes.</summary>
internal static class OwnerAuthEndpoints
{
    private const string Prefix = "/api/auth";
    internal const int CredentialBodyLimitBytes = 8 * 1024;
    internal const int WebAuthnBodyLimitBytes = 64 * 1024;
    private static readonly TimeSpan RequestDeadline = TimeSpan.FromSeconds(15);

    /// <summary>Registers browser auth without requiring configuration on bootstrap-only deployments.</summary>
    internal static void AddOwnerAuth(this IServiceCollection services)
    {
        services.AddSingleton(provider => new OwnerAuthAccess(provider.GetRequiredService<IConfiguration>(), provider.GetRequiredService<TimeProvider>()));
        services.AddSingleton(provider => new OwnerTotp(provider.GetRequiredService<IConfiguration>()));
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<OwnerAuthCeremonies>();
        services.AddSingleton<DevicePairings>();
        services.AddScoped<OwnerAuthStore>();
        services.AddScoped<DeviceTokenStore>();
        services.AddSingleton<IFido2>(provider =>
        {
            var access = provider.GetRequiredService<OwnerAuthAccess>();
            return new Fido2(new Fido2Configuration
            {
                RPID = access.Origin!.IdnHost,
                RPName = "Violet Evergarden",
                Origins = new HashSet<string> { access.CanonicalOrigin },
                ChallengeSize = 32,
            });
        });
    }

    /// <summary>Restricts forwarded scheme and client address to the explicitly trusted proxy.</summary>
    internal static void MapOwnerAuth(this WebApplication app)
    {
        var access = app.Services.GetRequiredService<OwnerAuthAccess>();
        if (access.Origin is null)
        {
            return;
        }
        if (access.Forwarding is { } forwarding)
        {
            app.UseWhen(context => context.Connection.RemoteIpAddress is not null &&
                    context.Request.Path.StartsWithSegments(Prefix, out var subpath) &&
                    !subpath.StartsWithSegments("/setup"),
                branch => branch.UseForwardedHeaders(forwarding));
        }
        // Eagerly resolve TOTP Data Protection storage at startup so misconfigured paths fail before serving traffic.
        _ = app.Services.GetRequiredService<OwnerTotp>();
        var routes = app.MapGroup(Prefix).AddEndpointFilter((invocation, next) => FilterAsync(invocation, next, access));
        routes.MapGet("/session", CheckSessionAsync);
        routes.MapPost("/logout", LogoutAsync);
        routes.MapOwnerPassword();
        routes.MapOwnerPasskeys();
        routes.MapDeviceAuth();
        routes.MapSignedResourceIssuance();
        routes.MapDeepEnrichmentRoutes();
        routes.MapTelegramBotRoutes();
    }

    /// <summary>Maps a cookie-independent extension pairing step with a separate rate quota.</summary>
    internal static void MapExtensionPairingPost(this RouteGroupBuilder routes, string route, Delegate handler) =>
        routes.MapPost(route, handler).WithMetadata(new ExtensionPairingAttempt(), new RequestSizeLimitAttribute(CredentialBodyLimitBytes));

    /// <summary>Applies the same rate, concurrency and body limits to every owner credential operation.</summary>
    internal static void MapCredentialPost(this RouteGroupBuilder routes, string route, Delegate handler, int maxBodyBytes = CredentialBodyLimitBytes) =>
        routes.MapPost(route, handler).WithMetadata(new CredentialAttempt(), new RequestSizeLimitAttribute(maxBodyBytes));

    /// <summary>Reads bounded JSON, including when a transfer has no Content-Length.</summary>
    internal static Task<T> ReadJsonAsync<T>(HttpContext context, int maxBodyBytes = CredentialBodyLimitBytes) where T : class =>
        ReadJsonAsync<T>(context.Request, maxBodyBytes, context.RequestAborted);

    /// <summary>Lets setup use the same body reader with its own request deadline.</summary>
    internal static async Task<T> ReadJsonAsync<T>(HttpRequest request, int maxBodyBytes, CancellationToken cancellationToken) where T : class
    {
        if (request.ContentLength > maxBodyBytes)
        {
            throw new BadHttpRequestException("Authentication request is too large.", StatusCodes.Status413PayloadTooLarge);
        }
        if (!request.HasJsonContentType())
        {
            throw new BadHttpRequestException("Authentication request must be JSON.", StatusCodes.Status415UnsupportedMediaType);
        }
        var buffer = new byte[maxBodyBytes + 1];
        try
        {
            var count = await request.Body.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, cancellationToken: cancellationToken);
            if (count > maxBodyBytes)
            {
                throw new BadHttpRequestException("Authentication request is too large.", StatusCodes.Status413PayloadTooLarge);
            }
            return JsonSerializer.Deserialize<T>(buffer.AsSpan(0, count), JsonSerializerOptions.Web) ?? throw new JsonException();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(buffer);
        }
    }

    /// <summary>Returns a bounded retry interval when all outstanding ceremony slots are in use.</summary>
    internal static IResult TooManyCeremonies(HttpContext context) => OwnerAuthResponses.TooManyRequests(context, OwnerAuthCeremonies.Lifetime);

    /// <summary>Checks TLS and CSRF before consuming credentials and keeps all responses out of caches.</summary>
    private static async ValueTask<object?> FilterAsync(EndpointFilterInvocationContext invocation, EndpointFilterDelegate next, OwnerAuthAccess access)
    {
        var context = invocation.HttpContext;
        context.Response.Headers.CacheControl = "no-store";
        var metadata = context.GetEndpoint()?.Metadata;
        var isPairingAttempt = metadata?.GetMetadata<ExtensionPairingAttempt>() is not null;
        // The extension start and exchange do not read cookies or use the owner's Origin header.
        if (!(isPairingAttempt ? access.IsTransportAllowed(context.Request) : access.IsAllowed(context.Request)))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }
        if (string.IsNullOrWhiteSpace(context.RequestServices.GetRequiredService<IConfiguration>().GetConnectionString("Violet")))
        {
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
        var isCredentialAttempt = metadata?.GetMetadata<CredentialAttempt>() is not null;
        var aborted = context.RequestAborted;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(aborted);
        deadline.CancelAfter(RequestDeadline);
        context.RequestAborted = deadline.Token;
        try
        {
            return await access.LimitAsync(invocation, next, isCredentialAttempt, isPairingAttempt);
        }
        catch (BadHttpRequestException exception)
        {
            return Results.StatusCode(exception.StatusCode);
        }
        catch (JsonException)
        {
            return Results.BadRequest();
        }
        catch (OperationCanceledException) when (!aborted.IsCancellationRequested)
        {
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
        catch (Exception exception) when (exception is NpgsqlException or DbUpdateException or OwnerTotpUnavailableException)
        {
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
        finally
        {
            context.RequestAborted = aborted;
        }
    }

    /// <summary>Checks the browser's server-backed session without extending its lifetime.</summary>
    private static async Task<IResult> CheckSessionAsync(HttpContext context, OwnerAuthStore store) =>
        await store.FindSessionAsync(context, context.RequestAborted) is null ? Results.Unauthorized() : Results.NoContent();

    /// <summary>Revokes only the current browser's session and clears its cookie.</summary>
    private static async Task<IResult> LogoutAsync(HttpContext context, OwnerAuthStore store)
    {
        var revoked = await store.RevokeAsync(context, context.RequestAborted);
        OwnerAuthCookies.Clear(context, OwnerAuthCookies.Session);
        return revoked == 1 ? Results.NoContent() : Results.Unauthorized();
    }

    /// <summary>Marks routes that spend the owner authentication attempt quota.</summary>
    private sealed class CredentialAttempt;

    /// <summary>Marks only the unauthenticated extension start and exchange routes.</summary>
    private sealed class ExtensionPairingAttempt;
}
