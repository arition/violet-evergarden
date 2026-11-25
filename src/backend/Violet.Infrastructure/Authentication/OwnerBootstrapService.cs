using System.Data;
using System.Security.Cryptography;
using System.Text;
using Isopoh.Cryptography.Argon2;
using Microsoft.EntityFrameworkCore;
using Violet.Infrastructure.Persistence;
using Violet.Infrastructure.Persistence.Entities;

namespace Violet.Infrastructure.Authentication;

/// <summary>Claims the single owner slot and commits setup credentials in one transaction.</summary>
public sealed class OwnerBootstrapService(VioletDbContext db)
{
    private const int MinPasswordRunes = 15;
    private const int MaxPasswordBytes = 1024;
    private const int Argon2TimeCost = 2;
    private const int Argon2MemoryCostKiB = 19 * 1024;
    private const int Argon2SaltBytes = 16;
    private const int Argon2HashBytes = 32;
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    /// <summary>Checks password length without trimming, truncating, or normalizing it.</summary>
    public static bool IsValidPassword(string? password)
    {
        if (password is null || password.Length is < MinPasswordRunes or > MaxPasswordBytes || string.IsNullOrWhiteSpace(password))
        {
            return false;
        }

        try
        {
            return Utf8.GetByteCount(password) <= MaxPasswordBytes && password.EnumerateRunes().Count() >= MinPasswordRunes;
        }
        catch (EncoderFallbackException)
        {
            return false;
        }
    }

    /// <summary>Checks the permanent setup lock, even if the owner account has been deleted.</summary>
    public Task<bool> IsCompleteAsync(CancellationToken cancellationToken) => db.OwnerBootstrapCompletions.AnyAsync(cancellationToken);

    /// <summary>Creates the owner and, for interactive setup, stores the digest of its new session token.</summary>
    /// <returns><see langword="false" /> if setup has already been completed.</returns>
    public async Task<bool> TryInitializeAsync(string password, byte[]? sessionTokenHash, CancellationToken cancellationToken)
    {
        if (!IsValidPassword(password))
        {
            throw new ArgumentException("The owner password does not meet setup requirements.", nameof(password));
        }

        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);
        // Claim the singleton before hashing. PostgreSQL admits only one claimant at a time across all replicas.
        var claimedRows = await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO owner_bootstrap_completion (id) VALUES ({OwnerAccount.SingletonId})
            ON CONFLICT (id) DO NOTHING
            """, cancellationToken);
        if (claimedRows == 0)
        {
            return false;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var now = DateTimeOffset.UtcNow;
        db.OwnerAccounts.Add(new OwnerAccount { PasswordHash = HashPassword(password), CreatedAt = now });
        if (sessionTokenHash is not null)
        {
            db.Sessions.Add(Session.Create(sessionTokenHash, now));
        }
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    /// <summary>Checks a login password against the Argon2id hash used by setup.</summary>
    public static bool VerifyPassword(string? password, string hash)
    {
        if (!IsValidPassword(password))
        {
            return false;
        }
        var passwordBytes = Utf8.GetBytes(password!);
        try
        {
            return Argon2.Verify(hash, passwordBytes, threads: 1);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(passwordBytes);
        }
    }

    /// <summary>Produces a salted PHC string with fixed Argon2id time and memory costs.</summary>
    private static string HashPassword(string password)
    {
        var passwordBytes = Utf8.GetBytes(password);
        var saltBytes = RandomNumberGenerator.GetBytes(Argon2SaltBytes);
        try
        {
            return Argon2.Hash(new Argon2Config
            {
                Type = Argon2Type.HybridAddressing,
                Version = Argon2Version.Nineteen,
                TimeCost = Argon2TimeCost,
                MemoryCost = Argon2MemoryCostKiB,
                Lanes = 1,
                Threads = 1,
                Password = passwordBytes,
                Salt = saltBytes,
                HashLength = Argon2HashBytes,
            });
        }
        finally
        {
            CryptographicOperations.ZeroMemory(passwordBytes);
            CryptographicOperations.ZeroMemory(saltBytes);
        }
    }
}
