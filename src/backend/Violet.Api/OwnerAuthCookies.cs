using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;

namespace Violet.Api;

/// <summary>Issues host-only cookies and hashes their opaque tokens for server-side lookup.</summary>
internal static class OwnerAuthCookies
{
    internal const string Session = "__Host-violet_session";
    private const int TokenBytes = 32;
    private const int EncodedTokenLength = 43;
    private const string Base64UrlCharacters = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";

    /// <summary>Creates a 256-bit token in the format used by setup and browser sessions.</summary>
    internal static (string Token, byte[] Hash) CreateToken()
    {
        Span<byte> randomBytes = stackalloc byte[TokenBytes];
        try
        {
            RandomNumberGenerator.Fill(randomBytes);
            var token = WebEncoders.Base64UrlEncode(randomBytes);
            return (token, HashToken(token)!);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(randomBytes);
        }
    }

    /// <summary>Rejects anything except a bounded Base64url token before hashing.</summary>
    internal static byte[]? HashToken(string? token)
    {
        if (token?.Length != EncodedTokenLength || token.AsSpan().ContainsAnyExcept(Base64UrlCharacters))
        {
            return null;
        }
        Span<byte> asciiBytes = stackalloc byte[EncodedTokenLength];
        try
        {
            Encoding.ASCII.GetBytes(token, asciiBytes);
            return SHA256.HashData(asciiBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(asciiBytes);
        }
    }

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
