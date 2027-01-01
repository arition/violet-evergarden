using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.HttpLogging;
using Microsoft.AspNetCore.Mvc;

namespace Violet.Api;

/// <summary>Maps Telegram bot settings and pairing under the browser authentication routes.</summary>
internal static class TelegramBotEndpoints
{
    private const int MaxTokenBodyBytes = 1024;

    /// <summary>Inherits the owner group's HTTPS, Origin, and deadline checks and disables HTTP logging so tokens and pairing codes are never logged.</summary>
    internal static void MapTelegramBotRoutes(this RouteGroupBuilder auth)
    {
        var routes = auth.MapGroup("/telegram")
            .WithMetadata(new RequestSizeLimitAttribute(0))
            .WithHttpLogging(HttpLoggingFields.None)
            .AddEndpointFilter(AuthorizeAsync);
        routes.MapGet("/settings", ReadSettingsAsync);
        routes.MapPut("/token", SaveTokenAsync).WithMetadata(new RequestSizeLimitAttribute(MaxTokenBodyBytes));
        routes.MapDelete("/token", RemoveTokenAsync);
        routes.MapPost("/pairing", StartPairingAsync);
        routes.MapDelete("/pairing", CancelPairingAsync);
        routes.MapDelete("/owner", UnpairOwnerAsync);
    }

    /// <summary>Requires an active owner session before reading request bodies and maps settings failures to fixed problem details.</summary>
    private static async ValueTask<object?> AuthorizeAsync(EndpointFilterInvocationContext invocation, EndpointFilterDelegate next)
    {
        var context = invocation.HttpContext;
        var owner = context.RequestServices.GetRequiredService<OwnerAuthStore>();
        if (await owner.FindSessionAsync(context, context.RequestAborted) is null)
        {
            return Results.Unauthorized();
        }
        if (context.GetEndpoint()?.Metadata.GetMetadata<IRequestSizeLimitMetadata>()?.MaxRequestBodySize == 0 &&
            await HasRequestBodyAsync(context.Request, context.RequestAborted))
        {
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        }
        try
        {
            return await next(invocation);
        }
        catch (TelegramBotSettingsRejectedException exception)
        {
            return Results.Problem(statusCode: exception.StatusCode, detail: exception.Message);
        }
        catch (TelegramBotKeyUnavailableException)
        {
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable,
                detail: "The server could not use its key storage. Try again later.");
        }
    }

    /// <summary>Detects non-empty bodies on zero-body routes, since servers enforce size limits only when reading the stream.</summary>
    private static async ValueTask<bool> HasRequestBodyAsync(HttpRequest request, CancellationToken cancellationToken) =>
        request.ContentLength > 0 || await request.Body.ReadAsync(new byte[1], cancellationToken) != 0;

    /// <summary>Returns the public settings view without the polling snapshot's decrypted token.</summary>
    private static async Task<IResult> ReadSettingsAsync(HttpContext context, TelegramBotSettingsStore store) =>
        Results.Ok((await store.ReadAsync(context.RequestAborted)).View);

    /// <summary>Validates and saves a new or replacement token.</summary>
    private static async Task<IResult> SaveTokenAsync(HttpContext context, TelegramBotSettingsStore store)
    {
        var request = await OwnerAuthEndpoints.ReadJsonAsync<TokenRequest>(context, MaxTokenBodyBytes);
        await store.SaveTokenAsync(request.Token, context.RequestAborted);
        return await ReadSettingsAsync(context, store);
    }

    /// <summary>Removes the bot and any paired account or pending challenge.</summary>
    private static async Task<IResult> RemoveTokenAsync(HttpContext context, TelegramBotSettingsStore store)
    {
        await store.RemoveTokenAsync(context.RequestAborted);
        return await ReadSettingsAsync(context, store);
    }

    /// <summary>Starts a pairing challenge and returns its one-time code and deep link alongside the updated settings.</summary>
    private static async Task<IResult> StartPairingAsync(HttpContext context, TelegramBotSettingsStore store)
    {
        var challenge = await store.StartPairingAsync(context.RequestAborted);
        var settings = (await store.ReadAsync(context.RequestAborted)).View;
        return Results.Ok(new { challenge.Code, challenge.DeepLink, challenge.ExpiresAt, Settings = settings });
    }

    /// <summary>Cancels any pending pairing challenge.</summary>
    private static async Task<IResult> CancelPairingAsync(HttpContext context, TelegramBotSettingsStore store)
    {
        await store.CancelPairingAsync(context.RequestAborted);
        return await ReadSettingsAsync(context, store);
    }

    /// <summary>Disconnects the paired Telegram account and keeps the saved bot token.</summary>
    private static async Task<IResult> UnpairOwnerAsync(HttpContext context, TelegramBotSettingsStore store)
    {
        await store.UnpairOwnerAsync(context.RequestAborted);
        return await ReadSettingsAsync(context, store);
    }

    /// <summary>Bot token payload. Rejects extra properties so callers cannot supply a Bot API origin.</summary>
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed class TokenRequest
    {
        public string? Token { get; init; }
    }
}
