namespace Violet.Api;

/// <summary>Issues host-only cookies for sessions and browser auth ceremonies.</summary>
internal static class OwnerAuthCookies
{
    internal const string Session = "__Host-violet_session";

    /// <summary>Writes or replaces a session or ceremony cookie.</summary>
    internal static void Append(HttpContext context, string name, string value, TimeSpan? maxAge = null) =>
        context.Response.Cookies.Append(name, value, CreateOptions(maxAge));

    /// <summary>Expires a cookie using the same host and path attributes as issuance.</summary>
    internal static void Clear(HttpContext context, string name) => context.Response.Cookies.Delete(name, CreateOptions());

    /// <summary>Builds host-only cookie attributes matching setup and browser sessions.</summary>
    private static CookieOptions CreateOptions(TimeSpan? maxAge = null) => new()
    {
        HttpOnly = true,
        SameSite = SameSiteMode.Lax,
        Secure = true,
        Path = "/",
        MaxAge = maxAge,
    };
}
