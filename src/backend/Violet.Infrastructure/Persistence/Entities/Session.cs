namespace Violet.Infrastructure.Persistence.Entities;

/// <summary>A web session identified by a hash of its opaque cookie token.</summary>
public sealed class Session
{
    /// <summary>Primary key for the session record.</summary>
    public Guid Id { get; init; }

    /// <summary>Singleton owner account that owns this session.</summary>
    public int OwnerAccountId { get; init; } = OwnerAccount.SingletonId;

    /// <summary>32-byte SHA-256 digest of the opaque session cookie value.</summary>
    public required byte[] TokenHash { get; init; }

    /// <summary>UTC timestamp when the session was issued.</summary>
    public DateTimeOffset CreatedAt { get; init; }

    /// <summary>UTC timestamp after which the session is no longer valid.</summary>
    public DateTimeOffset ExpiresAt { get; set; }

    /// <summary>UTC timestamp when the session was logged out or revoked, or <see langword="null" /> while active.</summary>
    public DateTimeOffset? RevokedAt { get; set; }
}
