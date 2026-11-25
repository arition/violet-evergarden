namespace Violet.Infrastructure.Persistence.Entities;

/// <summary>The sole owner. The database allows the row to be absent before setup.</summary>
public sealed class OwnerAccount
{
    /// <summary>Fixed primary key value enforced by the singleton check constraint.</summary>
    public const int SingletonId = 1;

    /// <summary>Singleton primary key (<see cref="SingletonId" />).</summary>
    public int Id { get; init; } = SingletonId;

    /// <summary>Argon2id password hash for web login.</summary>
    public required string PasswordHash { get; set; }

    /// <summary>Encrypted TOTP shared secret when two-factor verification is enabled.</summary>
    public byte[]? ProtectedTotpSecret { get; set; }

    /// <summary>Most recent accepted TOTP step, including enrollment confirmation.</summary>
    public long? LastTotpStep { get; set; }

    /// <summary>Random, stable WebAuthn user handle independent of the singleton database key.</summary>
    public Guid PasskeyUserHandle { get; init; }

    /// <summary>UTC timestamp when bootstrap setup created the owner account.</summary>
    public DateTimeOffset CreatedAt { get; init; }
}
