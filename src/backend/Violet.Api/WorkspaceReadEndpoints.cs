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

/// <summary>Maps search, library reads, owner curation, thumbnails, screenshots, and live events using the owner browser transport and session policy.</summary>
internal static class WorkspaceReadEndpoints
{
    internal const int MaxQueryChars = 512;
    private const int MaxThumbnailBytes = 1024 * 1024;
    private const int MaxScreenshotBytes = 16 * 1024 * 1024;
    private static readonly TimeSpan RequestDeadline = TimeSpan.FromSeconds(5);

    /// <summary>Returned inside the auth permit when the handler should run after the permit is released.</summary>
    private static readonly object AdmittedOutsidePermit = new();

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
        routes.MapOwnerCuration();
        routes.MapOwnerSettings();
        routes.MapDirectSave();
        routes.MapGet("/media/{id:guid}/thumbnail", ThumbnailAsync);
        routes.MapGet("/library/items/{id:guid}/screenshot", ScreenshotAsync);
        routes.MapGet("/events/stream", (HttpContext context, LibraryEvents events, OwnerAuthStore owner, TimeProvider clock,
            IHostApplicationLifetime lifetime) => new OwnerEventStream(events, owner, clock, lifetime, (Session)context.Items[typeof(Session)]!));
    }

    /// <summary>
    /// Checks canonical HTTPS, the request origin, and a live cookie. SSE and direct saves run after the auth permit is released;
    /// direct saves get the longer capture deadline once the session is confirmed.
    /// </summary>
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
        var isDirectSave = DirectSaveEndpoints.IsDirectSave(context);
        var requestAborted = context.RequestAborted;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
        deadline.CancelAfter(RequestDeadline);
        context.RequestAborted = deadline.Token;
        try
        {
            var admission = await access.LimitAsync(invocation, async _ =>
            {
                var owner = services.GetRequiredService<OwnerAuthStore>();
                if (await owner.FindSessionAsync(context, deadline.Token) is not { } session)
                {
                    return Results.Unauthorized();
                }
                context.Items[typeof(Session)] = session;
                return isDirectSave ? AdmittedOutsidePermit : await next(invocation);
            }, isCredentialAttempt: false, isPairingAttempt: false);
            if (!ReferenceEquals(admission, AdmittedOutsidePermit))
            {
                return admission;
            }
            deadline.CancelAfter(DirectSaveEndpoints.CaptureDeadline);
            return await next(invocation);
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

    /// <summary>Shares the text query limit with the Telegram search command.</summary>
    internal static bool IsValidSearchQuery(ReadOnlySpan<char> query) =>
        query.Length <= MaxQueryChars && !query.IsWhiteSpace() && !query.Contains('\0');

    /// <summary>Validates the query and preserves the standalone keyword path for latency-sensitive reads.</summary>
    private static async Task<IResult> SearchAsync(HttpContext context, LexicalSearch lexical, HybridSearch hybrid)
    {
        var queryValues = context.Request.Query["q"];
        if (queryValues.Count != 1 || queryValues[0] is not { } query || !IsValidSearchQuery(query))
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
        SetPrivateImageHeaders(context);
        if (context.RequestServices.ResolveConfiguredBlobStore() is not { } blobs)
        {
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
        var digest = await db.Assets.Where(asset => asset.Id == id).Select(asset => asset.ThumbnailBlob)
            .SingleOrDefaultAsync(context.RequestAborted);
        return await ReadVerifiedImageAsync(blobs, digest, MaxThumbnailBytes, bytes => IsWebp(bytes) ? "image/webp" : null,
            context.RequestAborted);
    }

    /// <summary>
    /// Serves the stored full-page screenshot of a Vault webpage to the owner's own page. Only verified PNG or WebP bytes are
    /// returned, under the same private headers as thumbnails.
    /// </summary>
    private static async Task<IResult> ScreenshotAsync(Guid id, HttpContext context, VioletDbContext db)
    {
        SetPrivateImageHeaders(context);
        if (context.RequestServices.ResolveConfiguredBlobStore() is not { } blobs)
        {
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
        var digest = await db.Items.Where(item => item.Id == id && item.Kind == ItemKind.Webpage && item.Tier == StorageTier.Vault)
            .Select(item => item.VisualSnapshotBlob).SingleOrDefaultAsync(context.RequestAborted);
        return await ReadVerifiedImageAsync(blobs, digest, MaxScreenshotBytes,
            bytes => IsPng(bytes) ? "image/png" : IsWebp(bytes) ? "image/webp" : null, context.RequestAborted);
    }

    /// <summary>Keeps a cookie-authorized image out of other origins, other documents' scripts, and MIME sniffing.</summary>
    private static void SetPrivateImageHeaders(HttpContext context)
    {
        var headers = context.Response.Headers;
        headers["Referrer-Policy"] = "no-referrer";
        headers["Cross-Origin-Resource-Policy"] = "same-origin";
        headers.XContentTypeOptions = "nosniff";
        headers.ContentSecurityPolicy = "sandbox; default-src 'none'";
    }

    /// <summary>
    /// Buffers the blob so corrupt bytes never reach the response before digest verification, then returns it only when
    /// <paramref name="detectType" /> recognizes its format. A missing, corrupt or unrecognized blob is a 404.
    /// </summary>
    private static async Task<IResult> ReadVerifiedImageAsync(ContentAddressedBlobStore blobs, string? digest, int maxBytes,
        Func<ReadOnlySpan<byte>, string?> detectType, CancellationToken cancellationToken)
    {
        if (digest is null)
        {
            return Results.NotFound();
        }
        try
        {
            using var content = new MemoryStream();
            await blobs.CopyToAsync(digest, content, BlobEncoding.Raw, maxBytes, cancellationToken);
            var bytes = content.GetBuffer().AsMemory(0, (int)content.Length);
            return detectType(bytes.Span) is { } contentType ? Results.Bytes(bytes, contentType) : Results.NotFound();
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

    /// <summary>Checks the RIFF container header of a WebP file.</summary>
    private static bool IsWebp(ReadOnlySpan<byte> bytes) =>
        bytes.Length >= 12 && bytes[..4].SequenceEqual("RIFF"u8) && bytes[8..12].SequenceEqual("WEBP"u8);

    /// <summary>Checks the eight-byte PNG signature.</summary>
    private static bool IsPng(ReadOnlySpan<byte> bytes) => bytes.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);

    /// <summary>Marks workspace read endpoints that use owner HTTPS forwarding.</summary>
    private sealed class WorkspaceReadRoute;
}
