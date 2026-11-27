using Microsoft.Net.Http.Headers;

namespace Violet.Api;

/// <summary>
/// Serves the built web workspace from the web root on the API origin so browser requests stay same-origin and
/// the session cookie needs no CORS. Paths under <c>/api</c> never fall back to the app shell.
/// </summary>
internal static class SpaHosting
{
    private const string AppShellPath = "/index.html";
    private const string FingerprintedAssetsPath = "/assets";
    private const string ApiPath = "/api";

    /// <summary>
    /// Serves built files and rewrites unmatched client routes such as <c>/items/{id}</c> to the app shell. Rewriting runs
    /// only after routing finds no endpoint, keeping 404 and 405 responses on API routes. Without a built app in the web
    /// root, client routes return 404.
    /// </summary>
    internal static void UseSpa(this WebApplication app)
    {
        app.Use((context, next) =>
        {
            if (IsClientRoute(context))
            {
                context.Request.Path = AppShellPath;
            }
            return next(context);
        });
        app.UseStaticFiles(new StaticFileOptions
        {
            OnPrepareResponse = context => SetCacheHeaders(context.Context.Request.Path, context.Context.Response),
        });
    }

    /// <summary>Selects unmatched GET or HEAD requests outside the API and asset paths with no file extension.</summary>
    private static bool IsClientRoute(HttpContext context)
    {
        var request = context.Request;
        return context.GetEndpoint() is null && (HttpMethods.IsGet(request.Method) || HttpMethods.IsHead(request.Method)) &&
            !request.Path.StartsWithSegments(ApiPath, StringComparison.OrdinalIgnoreCase) &&
            !request.Path.StartsWithSegments(FingerprintedAssetsPath, StringComparison.OrdinalIgnoreCase) &&
            !Path.HasExtension(request.Path.Value);
    }

    /// <summary>
    /// Vite fingerprints everything under <c>/assets</c>, so those files never change at a URL. Other files, including the
    /// app shell, are revalidated so a new deployment takes effect on the next load.
    /// </summary>
    private static void SetCacheHeaders(PathString path, HttpResponse response)
    {
        response.GetTypedHeaders().CacheControl = path.StartsWithSegments(FingerprintedAssetsPath, StringComparison.Ordinal)
            ? new CacheControlHeaderValue { Public = true, MaxAge = TimeSpan.FromDays(365), Extensions = { new NameValueHeaderValue("immutable") } }
            : new CacheControlHeaderValue { NoCache = true };
        response.Headers[HeaderNames.XContentTypeOptions] = "nosniff";
    }
}
