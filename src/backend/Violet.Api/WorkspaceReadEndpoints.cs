using Microsoft.AspNetCore.HttpLogging;
using Microsoft.AspNetCore.HttpOverrides;
using Npgsql;
using Violet.Infrastructure.Enrichment;
using Violet.Infrastructure.Persistence.Entities;
using Violet.Infrastructure.Search;

namespace Violet.Api;

/// <summary>Maps search and live events using the existing owner browser transport and session policy.</summary>
internal static class WorkspaceReadEndpoints
{
    private const int MaxQueryChars = 512;
    private static readonly TimeSpan RequestDeadline = TimeSpan.FromSeconds(5);

    /// <summary>Maps only the protected read routes and applies trusted forwarding only to those endpoints.</summary>
    internal static void MapWorkspaceReads(this WebApplication app)
    {
        var access = app.Services.GetRequiredService<OwnerAuthAccess>();
        if (access.Origin is null)
        {
            return;
        }
        if (access.Forwarding is { } forwarding)
        {
            app.UseWhen(context => context.Connection.RemoteIpAddress is not null &&
                    context.GetEndpoint()?.Metadata.GetMetadata<WorkspaceReadRoute>() is not null,
                branch => branch.UseForwardedHeaders(forwarding));
        }
        var routes = app.MapGroup("/api").WithMetadata(new WorkspaceReadRoute())
            .WithHttpLogging(HttpLoggingFields.None)
            .AddEndpointFilter((invocation, next) => AuthorizeAsync(invocation, next, access));
        routes.MapGet("/search", SearchAsync);
        routes.MapGet("/events/stream", (HttpContext context, LibraryEvents events, OwnerAuthStore owner, TimeProvider clock,
            IHostApplicationLifetime lifetime) => new OwnerEventStream(events, owner, clock, lifetime, (Session)context.Items[typeof(Session)]!));
    }

    /// <summary>Checks canonical HTTPS and a live cookie before a read; does not hold the auth permit during SSE.</summary>
    private static async ValueTask<object?> AuthorizeAsync(EndpointFilterInvocationContext invocation, EndpointFilterDelegate next,
        OwnerAuthAccess access)
    {
        var context = invocation.HttpContext;
        context.Response.Headers.CacheControl = "no-store";
        if (!access.IsAllowed(context.Request))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }
        var services = context.RequestServices;
        if (string.IsNullOrWhiteSpace(services.GetRequiredService<IConfiguration>().GetConnectionString("Violet")))
        {
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
        var requestAborted = context.RequestAborted;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        deadline.CancelAfter(RequestDeadline);
        context.RequestAborted = deadline.Token;
        try
        {
            return await access.LimitAsync(invocation, async _ =>
            {
                var owner = services.GetRequiredService<OwnerAuthStore>();
                if (await owner.FindSessionAsync(context, deadline.Token) is not { } session)
                {
                    return Results.Unauthorized();
                }
                context.Items[typeof(Session)] = session;
                return await next(invocation);
            }, isCredentialAttempt: false, isPairingAttempt: false);
        }
        catch (OperationCanceledException) when (!requestAborted.IsCancellationRequested)
        {
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
        catch (NpgsqlException)
        {
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
        finally
        {
            context.RequestAborted = requestAborted;
        }
    }

    /// <summary>Rejects oversized, missing or invalid input before sending it to the lexical index.</summary>
    private static async Task<IResult> SearchAsync(HttpContext context, LexicalSearch search)
    {
        var queryValues = context.Request.Query["q"];
        if (queryValues.Count != 1 || queryValues[0] is not { Length: <= MaxQueryChars } query ||
            string.IsNullOrWhiteSpace(query) || query.Contains('\0'))
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest,
                detail: $"A single non-blank q of at most {MaxQueryChars} characters is required; null characters are not allowed.");
        }
        return Results.Ok(await search.FindAsync(query.Trim(), context.RequestAborted));
    }

    /// <summary>Marks the two workspace read endpoints that use owner HTTPS forwarding.</summary>
    private sealed class WorkspaceReadRoute;
}
