using System.Security;
using System.Security.Cryptography;
using Microsoft.AspNetCore.DataProtection;
using OtpNet;

namespace Violet.Api;

/// <summary>Encrypts TOTP secrets with the operator's durable key ring and verifies time steps.</summary>
internal sealed class OwnerTotp
{
    private const int SecretBytes = 20;
    private const int CodeDigits = 6;
    private readonly string? keyDirectory;
    private readonly IDataProtectionProvider? keyRing;
    private static readonly VerificationWindow Window = new(previous: 1, future: 1);

    /// <summary>Uses only the configured directory and never falls back to an ephemeral host key ring.</summary>
    internal OwnerTotp(IConfiguration configuration)
    {
        keyDirectory = configuration["OwnerAuth:TotpKeyDirectory"];
        if (keyDirectory is not null)
        {
            if (!Path.IsPathFullyQualified(keyDirectory))
            {
                throw new InvalidOperationException("OwnerAuth:TotpKeyDirectory must be an absolute path.");
            }
            keyRing = DataProtectionProvider.Create(new DirectoryInfo(keyDirectory), builder => builder.SetApplicationName("Violet.OwnerAuth"));
        }
    }

    /// <summary>Creates a random enrollment secret and protects the copy kept by the server.</summary>
    internal (string Base32Secret, byte[] ProtectedSecret) CreateSecret(Guid ownerHandle)
    {
        var secret = RandomNumberGenerator.GetBytes(SecretBytes);
        try
        {
            var protectedSecret = CreateProtector(ownerHandle).Protect(secret);
            RequireStoredKeys();
            return (Base32Encoding.ToString(secret), protectedSecret);
        }
        catch (Exception exception) when (exception is CryptographicException or IOException or UnauthorizedAccessException or SecurityException)
        {
            throw new OwnerTotpUnavailableException();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(secret);
        }
    }

    /// <summary>Returns the matched step only if the code is newer than the last accepted step.</summary>
    internal long? MatchStep(Guid ownerHandle, byte[] protectedSecret, string? code, long? lastStep, DateTimeOffset now)
    {
        if (code?.Length != CodeDigits || code.AsSpan().ContainsAnyExceptInRange('0', '9'))
        {
            return null;
        }
        byte[]? secret = null;
        try
        {
            var protector = CreateProtector(ownerHandle);
            RequireStoredKeys();
            secret = protector.Unprotect(protectedSecret);
            var totp = new Totp(secret);
            return totp.VerifyTotp(now.UtcDateTime, code, out var step, Window) && (lastStep is null || step > lastStep) ? step : null;
        }
        catch (Exception exception) when (exception is CryptographicException or IOException or UnauthorizedAccessException or SecurityException)
        {
            throw new OwnerTotpUnavailableException();
        }
        finally
        {
            if (secret is not null)
            {
                CryptographicOperations.ZeroMemory(secret);
            }
        }
    }

    /// <summary>Scopes encrypted secrets to this owner and the TOTP use case.</summary>
    private IDataProtector CreateProtector(Guid ownerHandle) => keyRing is not null && Directory.Exists(keyDirectory)
        ? keyRing.CreateProtector("TotpSecret", ownerHandle.ToString("N")) : throw new OwnerTotpUnavailableException();

    /// <summary>Rejects cached in-memory keys if the underlying key directory no longer holds key files.</summary>
    private void RequireStoredKeys()
    {
        if (!Directory.EnumerateFiles(keyDirectory!, "key-*.xml").Any())
        {
            throw new OwnerTotpUnavailableException();
        }
    }
}

/// <summary>The deployment cannot safely protect or read a TOTP secret.</summary>
internal sealed class OwnerTotpUnavailableException : Exception;
