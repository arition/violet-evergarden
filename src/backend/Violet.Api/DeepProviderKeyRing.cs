using System.Security;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Violet.Infrastructure.Enrichment;

namespace Violet.Api;

/// <summary>
/// Encrypts owner-entered provider API keys with a Data Protection key ring in the operator's directory. Without that directory
/// the owner can only choose endpoints that need no key; the process never falls back to an ephemeral key ring.
/// </summary>
internal sealed class DeepProviderKeyRing : IDeepProviderKeyRing
{
    private readonly string? keyDirectory;
    private readonly IDataProtectionProvider? keyRing;

    /// <summary>Reads <c>DeepEnrichment:OwnerSettings:KeyDirectory</c>, which must be an absolute path when set.</summary>
    internal DeepProviderKeyRing(IConfiguration configuration)
    {
        keyDirectory = configuration["DeepEnrichment:OwnerSettings:KeyDirectory"];
        if (keyDirectory is not null)
        {
            if (!Path.IsPathFullyQualified(keyDirectory))
            {
                throw new InvalidOperationException("DeepEnrichment:OwnerSettings:KeyDirectory must be an absolute path.");
            }
            keyRing = DataProtectionProvider.Create(new DirectoryInfo(keyDirectory), builder => builder.SetApplicationName("Violet.DeepEnrichment"));
        }
    }

    /// <inheritdoc />
    public bool IsAvailable => keyRing is not null && Directory.Exists(keyDirectory);

    /// <inheritdoc />
    public byte[] Protect(string provider, string baseUrl, string apiKey)
    {
        var plaintext = Encoding.UTF8.GetBytes(apiKey);
        try
        {
            var protectedKey = CreateProtector(provider, baseUrl).Protect(plaintext);
            RequireStoredKeys();
            return protectedKey;
        }
        catch (Exception exception) when (exception is CryptographicException or IOException or UnauthorizedAccessException or SecurityException)
        {
            throw new DeepProviderKeyUnavailableException();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    /// <inheritdoc />
    public string Unprotect(string provider, string baseUrl, byte[] protectedKey)
    {
        byte[]? plaintext = null;
        try
        {
            var protector = CreateProtector(provider, baseUrl);
            RequireStoredKeys();
            plaintext = protector.Unprotect(protectedKey);
            return Encoding.UTF8.GetString(plaintext);
        }
        catch (Exception exception) when (exception is CryptographicException or IOException or UnauthorizedAccessException or SecurityException)
        {
            throw new DeepProviderKeyUnavailableException();
        }
        finally
        {
            if (plaintext is not null)
            {
                CryptographicOperations.ZeroMemory(plaintext);
            }
        }
    }

    /// <summary>Binds each payload to one provider operation and its canonical base URL, so a key cannot follow another endpoint.</summary>
    private IDataProtector CreateProtector(string provider, string baseUrl) => keyRing is not null && Directory.Exists(keyDirectory)
        ? keyRing.CreateProtector("DeepProviderApiKey", provider, baseUrl) : throw new DeepProviderKeyUnavailableException();

    /// <summary>Rejects cached in-memory keys if the key directory no longer holds key files.</summary>
    private void RequireStoredKeys()
    {
        if (!Directory.EnumerateFiles(keyDirectory!, "key-*.xml").Any())
        {
            throw new DeepProviderKeyUnavailableException();
        }
    }
}
