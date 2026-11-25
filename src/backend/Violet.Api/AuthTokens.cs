using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;

namespace Violet.Api;

/// <summary>Creates opaque credentials and hashes them for lookup without storing the raw values.</summary>
internal static class AuthTokens
{
    internal const string DevicePrefix = "ve_pat_";
    private const int TokenBytes = 32;
    private const int EncodedTokenLength = 43;
    private const string Base64UrlCharacters = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";

    /// <summary>Creates an independently random 256-bit credential with an optional credential prefix.</summary>
    internal static (string Token, byte[] Digest) Create(string prefix = "")
    {
        Span<byte> randomBytes = stackalloc byte[TokenBytes];
        try
        {
            RandomNumberGenerator.Fill(randomBytes);
            var token = prefix + WebEncoders.Base64UrlEncode(randomBytes);
            return (token, Hash(token, prefix)!);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(randomBytes);
        }
    }

    /// <summary>Validates the format before hashing the full credential, including any prefix.</summary>
    internal static byte[]? Hash(string? token, string prefix = "") =>
        token is null ? null : Hash(token.AsSpan(), prefix);

    /// <summary>Validates a credential slice before hashing its ASCII bytes without allocating a substring.</summary>
    internal static byte[]? Hash(ReadOnlySpan<char> token, string prefix = "")
    {
        if (token.Length != prefix.Length + EncodedTokenLength || !token.StartsWith(prefix, StringComparison.Ordinal) ||
            token[prefix.Length..].ContainsAnyExcept(Base64UrlCharacters))
        {
            return null;
        }
        Span<byte> asciiBytes = stackalloc byte[token.Length];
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
}
