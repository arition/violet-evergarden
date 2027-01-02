using System.Security;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Violet.Infrastructure.Enrichment;

namespace Violet.Api;

/// <summary>Encrypts owner-entered provider API keys with a persistent Data Protection key ring in the configured directory or local user profile.</summary>
internal sealed class DeepProviderKeyRing : IDeepProviderKeyRing
{
    private const string ConfigurationKey = "DeepEnrichment:OwnerSettings:KeyDirectory";
    private const string ApplicationName = "Violet.DeepEnrichment";
    private const string KeyPurpose = "DeepProviderApiKey";
    private const string KeyRingDirectoryName = "DataProtection-Keys";
    private const string KeyFilePattern = "key-*.xml";

    private readonly string? keyDirectory;
    private readonly IDataProtectionProvider? keyRing;

    /// <summary>Resolves the key ring directory from configuration or the current user's profile.</summary>
    internal DeepProviderKeyRing(IConfiguration configuration)
        : this(
            configuration,
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            OperatingSystem.IsWindows() ? null : Environment.GetEnvironmentVariable("HOME"))
    {
    }

    /// <summary>Accepts explicit profile paths so tests can run against isolated directories.</summary>
    internal DeepProviderKeyRing(IConfiguration configuration, string localApplicationData, string? unixHome)
    {
        keyDirectory = ResolveKeyDirectory(configuration[ConfigurationKey], localApplicationData, unixHome);
        if (keyDirectory is null)
        {
            return;
        }

        try
        {
            var directory = Directory.CreateDirectory(keyDirectory);
            keyRing = DataProtectionProvider.Create(directory, builder => builder.SetApplicationName(ApplicationName));
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException)
        {
            throw new InvalidOperationException($"{ConfigurationKey} must be a valid absolute path.", exception);
        }
        catch (Exception exception) when (IsKeyStorageFailure(exception))
        {
            // Keyless endpoints remain usable when the host filesystem is read-only.
            keyRing = null;
        }
    }

    /// <summary>Probes directory write access so a read-only mount or deleted directory never falls back to cached in-memory keys.</summary>
    public bool IsAvailable
    {
        get
        {
            if (keyRing is null || keyDirectory is null)
            {
                return false;
            }
            try
            {
                var probePath = Path.Combine(keyDirectory, Path.GetRandomFileName());
                using var probe = new FileStream(probePath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
                probe.WriteByte(0);
                return true;
            }
            catch (Exception exception) when (IsKeyStorageFailure(exception))
            {
                return false;
            }
        }
    }

    /// <inheritdoc />
    public byte[] Protect(string provider, string baseUrl, string apiKey)
    {
        var protector = CreateProtector(provider, baseUrl);
        var plaintext = Encoding.UTF8.GetBytes(apiKey);
        try
        {
            var protectedKey = protector.Protect(plaintext);
            RequireStoredKeys();
            return protectedKey;
        }
        catch (Exception exception) when (IsKeyStorageFailure(exception))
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
        var protector = CreateProtector(provider, baseUrl);
        byte[]? plaintext = null;
        try
        {
            RequireStoredKeys();
            plaintext = protector.Unprotect(protectedKey);
            return Encoding.UTF8.GetString(plaintext);
        }
        catch (Exception exception) when (IsKeyStorageFailure(exception))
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

    /// <summary>Binds each ciphertext to one provider operation and canonical base URL so a saved key cannot be reused for another endpoint.</summary>
    private IDataProtector CreateProtector(string provider, string baseUrl) => IsAvailable
        ? keyRing!.CreateProtector(KeyPurpose, provider, baseUrl)
        : throw new DeepProviderKeyUnavailableException();

    /// <summary>Fails closed if Data Protection fell back to an in-memory key or key files were deleted.</summary>
    private void RequireStoredKeys()
    {
        if (!Directory.EnumerateFiles(keyDirectory!, KeyFilePattern).Any())
        {
            throw new DeepProviderKeyUnavailableException();
        }
    }

    /// <summary>Selects the configured key directory, or falls back to ASP.NET Core's local profile directory.</summary>
    private static string? ResolveKeyDirectory(string? configuredDirectory, string localApplicationData, string? unixHome)
    {
        if (!string.IsNullOrEmpty(configuredDirectory))
        {
            if (!Path.IsPathFullyQualified(configuredDirectory) || configuredDirectory.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
            {
                throw new InvalidOperationException($"{ConfigurationKey} must be an absolute path.");
            }
            return configuredDirectory;
        }
        if (Path.IsPathFullyQualified(localApplicationData))
        {
            return Path.Combine(localApplicationData, "ASP.NET", KeyRingDirectoryName);
        }
        if (localApplicationData.Length == 0 && unixHome is not null && Path.IsPathFullyQualified(unixHome))
        {
            return Path.Combine(unixHome, ".aspnet", KeyRingDirectoryName);
        }
        return null;
    }

    /// <summary>Matches cryptographic and filesystem exceptions raised when key storage cannot be read or written.</summary>
    private static bool IsKeyStorageFailure(Exception exception) =>
        exception is CryptographicException or IOException or UnauthorizedAccessException or SecurityException;
}
