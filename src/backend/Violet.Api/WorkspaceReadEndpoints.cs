using Microsoft.AspNetCore.HttpLogging;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Violet.Infrastructure.BlobStorage;
using Violet.Infrastructure.Enrichment;
using Violet.Infrastructure.Persistence;
using Violet.Infrastructure.Persistence.Entities;
using Violet.Infrastructure.Search;

namespace Violet.Api;

/// <summary>Maps search, library listing, thumbnails, and live events using the owner browser transport and session policy.</summary>
internal static class WorkspaceReadEndpoints
{
    private const int MaxQueryChars = 512;
    private const int MaxThumbnailBytes = 1024 * 1024;
    private static readonly TimeSpan RequestDeadline = TimeSpan.FromSeconds(5);

    /// <summary>Maps protected workspace queries and applies trusted forwarding only to those endpoints.</summary>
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
        routes.MapImageSearch();
        routes.MapLibraryReads();
        routes.MapGet("/media/{id:guid}/thumbnail", ThumbnailAsync);
        routes.MapGet("/events/stream", (HttpContext context, LibraryEvents events, OwnerAuthStore owner, TimeProvider clock,
            IHostApplicationLifetime lifetime) => new OwnerEventStream(events, owner, clock, lifetime, (Session)context.Items[typeof(Session)]!));
    }

    /// <summary>Checks canonical HTTPS, the request origin, and a live cookie without holding the auth permit during SSE.</summary>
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

    /// <summary>Validates the query and preserves the standalone keyword path for latency-sensitive reads.</summary>
    private static async Task<IResult> SearchAsync(HttpContext context, LexicalSearch lexical, HybridSearch hybrid)
    {
        var queryValues = context.Request.Query["q"];
        if (queryValues.Count != 1 || queryValues[0] is not { Length: <= MaxQueryChars } query ||
            string.IsNullOrWhiteSpace(query) || query.Contains('\0'))
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest,
                detail: $"A single non-blank q of at most {MaxQueryChars} characters is required; null characters are not allowed.");
        }
        var mode = context.Request.Query["mode"];
        if (mode.Count > 1 || mode.Count == 1 && mode[0] != "keyword")
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, detail: "Omit mode for hybrid search or use mode=keyword.");
        }
        var trimmedQuery = query.Trim();
        return mode.Count == 1
            ? Results.Ok(await lexical.FindAsync(trimmedQuery, context.RequestAborted))
            : Results.Ok(await hybrid.FindAsync(trimmedQuery, context.RequestAborted));
    }

    /// <summary>Serves only the verified preview derivative, never an original image or caller-supplied digest.</summary>
    private static async Task<IResult> ThumbnailAsync(Guid id, HttpContext context, VioletDbContext db)
    {
        var headers = context.Response.Headers;
        headers["Referrer-Policy"] = "no-referrer";
        headers["Cross-Origin-Resource-Policy"] = "same-origin";
        headers.XContentTypeOptions = "nosniff";
        headers.ContentSecurityPolicy = "sandbox; default-src 'none'";
        if (context.RequestServices.ResolveConfiguredBlobStore() is not { } blobs)
        {
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
        var digest = await db.Assets.Where(asset => asset.Id == id).Select(asset => asset.ThumbnailBlob)
            .SingleOrDefaultAsync(context.RequestAborted);
        if (digest is null)
        {
            return Results.NotFound();
        }
        try
        {
            using var content = new MemoryStream();
            await blobs.CopyToAsync(digest, content, BlobEncoding.Raw, MaxThumbnailBytes, context.RequestAborted);
            var bytes = content.GetBuffer().AsMemory(0, (int)content.Length);
            return bytes.Length >= 12 && bytes.Span[..4].SequenceEqual("RIFF"u8) && bytes.Span[8..12].SequenceEqual("WEBP"u8)
                ? Results.Bytes(bytes, "image/webp") : Results.NotFound();
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException or InvalidDataException)
        {
            return Results.NotFound();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
    }

    /// <summary>Marks workspace read endpoints that use owner HTTPS forwarding.</summary>
    private sealed class WorkspaceReadRoute;
}
