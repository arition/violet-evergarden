using Microsoft.AspNetCore.HttpLogging;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Violet.Infrastructure.BlobStorage;
using Violet.Infrastructure.Persistence;
using Violet.Infrastructure.Persistence.Entities;
using ZstdSharp;

namespace Violet.Api;

/// <summary>Issues links under owner auth and serves only the stored resource named by a valid link.</summary>
internal static class SignedResourceEndpoints
{
    private const int MaxBlobBytes = 16 * 1024 * 1024;
    private const string SnapshotCsp = "sandbox; default-src 'none'; img-src data: blob:; style-src 'unsafe-inline'; font-src data:";
    private const string MediaCsp = "sandbox; default-src 'none'";

    /// <summary>Reuses the owner auth group's HTTPS, origin, and request limits for issuance.</summary>
    internal static void MapSignedResourceIssuance(this RouteGroupBuilder auth) =>
        auth.MapPost("/signed-links/{kind}/{id:guid}", IssueAsync).WithHttpLogging(HttpLoggingFields.None);

    /// <summary>Maps scoped reads on the configured HTTPS host without requiring an Origin header or owner credentials.</summary>
    internal static void MapSignedResourceReads(this WebApplication app)
    {
        var access = app.Services.GetRequiredService<OwnerAuthAccess>();
        if (access.Origin is null)
        {
            return;
        }
        if (access.Forwarding is { } forwarding)
        {
            app.UseWhen(context => context.Connection.RemoteIpAddress is not null &&
                    context.GetEndpoint()?.Metadata.GetMetadata<SignedReadRoute>() is not null,
                branch => branch.UseForwardedHeaders(forwarding));
        }
        var links = app.Services.GetRequiredService<SignedResourceLinks>();
        MapRead(SignedResourceLinks.SnapshotPath, SignedResourceKind.Snapshot);
        MapRead(SignedResourceLinks.MediaPath, SignedResourceKind.Media);

        void MapRead(string path, SignedResourceKind kind) =>
            app.MapGet(path + SignedResourceLinks.RawRoute, (Guid id, HttpContext context) => ReadAsync(context, access, links, kind, id))
                .WithMetadata(new SignedReadRoute()).WithHttpLogging(HttpLoggingFields.None);
    }

    /// <summary>Checks the owner session before disclosing whether a resource can be linked.</summary>
    private static async Task<IResult> IssueAsync(string kind, Guid id, HttpContext context, OwnerAuthStore owner,
        VioletDbContext db, SignedResourceLinks links)
    {
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        var cancellationToken = context.RequestAborted;
        if (await owner.FindSessionAsync(context, cancellationToken) is null)
        {
            return Results.Unauthorized();
        }
        if (!links.IsConfigured)
        {
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
        if (SignedResourceLinks.ParseKind(kind) is not { } scopedKind ||
            await FindBlobAsync(db, scopedKind, id, cancellationToken) is null)
        {
            return Results.NotFound();
        }
        return Results.Ok(new { url = links.CreateUrl(scopedKind, id) });
    }

    /// <summary>Verifies the scoped token before looking up metadata or opening any blob.</summary>
    private static async Task<IResult> ReadAsync(HttpContext context, OwnerAuthAccess access, SignedResourceLinks links,
        SignedResourceKind kind, Guid id)
    {
        var headers = context.Response.Headers;
        headers.CacheControl = "no-store";
        headers["Referrer-Policy"] = "no-referrer";
        headers.XContentTypeOptions = "nosniff";
        headers.ContentSecurityPolicy = kind == SignedResourceKind.Snapshot ? SnapshotCsp : MediaCsp;
        if (!access.IsTransportAllowed(context.Request))
        {
            return Results.StatusCode(StatusCodes.Status403Forbidden);
        }
        if (!links.IsValid(kind, id, context.Request.Query))
        {
            return Results.Unauthorized();
        }
        var services = context.RequestServices;
        var configuration = services.GetRequiredService<IConfiguration>();
        if (string.IsNullOrWhiteSpace(configuration.GetConnectionString("Violet")) ||
            configuration["Ingestion:BlobRoot"] is not { } root || !Path.IsPathFullyQualified(root))
        {
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }

        try
        {
            var db = services.GetRequiredService<VioletDbContext>();
            if (await FindBlobAsync(db, kind, id, context.RequestAborted) is not { } blob)
            {
                return Results.NotFound();
            }
            var blobs = services.GetRequiredService<ContentAddressedBlobStore>();
            // Buffer at most one upload so corrupt bytes never reach the response before digest verification.
            using var content = new MemoryStream();
            await blobs.CopyToAsync(blob.Digest, content, blob.Encoding, MaxBlobBytes, context.RequestAborted);
            return Results.Bytes(content.GetBuffer().AsMemory(0, (int)content.Length), blob.ContentType);
        }
        catch (Exception exception) when (exception is FileNotFoundException or DirectoryNotFoundException or InvalidDataException or ZstdException)
        {
            return Results.NotFound();
        }
        catch (Exception exception) when (exception is NpgsqlException or IOException or UnauthorizedAccessException)
        {
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
    }

    /// <summary>Resolves only the allowed blob column for this resource kind; callers never supply a digest or path.</summary>
    private static async Task<SignedBlob?> FindBlobAsync(VioletDbContext db, SignedResourceKind kind, Guid id, CancellationToken cancellationToken)
    {
        if (kind == SignedResourceKind.Snapshot)
        {
            var digest = await db.Items.Where(item => item.Id == id && item.Kind == ItemKind.Webpage && item.Tier == StorageTier.Vault)
                .Select(item => item.HtmlSnapshotBlob).SingleOrDefaultAsync(cancellationToken);
            return digest is null ? null : new SignedBlob(digest, "text/html; charset=utf-8", BlobEncoding.ZstandardHtml);
        }

        var asset = await db.Assets.Where(asset => asset.Id == id).Select(asset => new { asset.Sha256, asset.MimeType })
            .SingleOrDefaultAsync(cancellationToken);
        return asset?.MimeType is "image/jpeg" or "image/png" or "image/webp" or "image/gif"
            ? new SignedBlob(asset.Sha256, asset.MimeType, BlobEncoding.Raw) : null;
    }

    /// <summary>Marks the endpoints that accept the owner origin's trusted HTTPS forwarding policy.</summary>
    private sealed class SignedReadRoute;

    /// <summary>Links trusted database metadata to the expected blob encoding and HTTP content type.</summary>
    private sealed record SignedBlob(string Digest, string ContentType, BlobEncoding Encoding);
}
