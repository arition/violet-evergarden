namespace Violet.Infrastructure.Persistence.Entities;

/// <summary>A named extension credential stored as a SHA-256 hash.</summary>
public sealed class DeviceToken
{
    /// <summary>Primary key used to list or revoke this paired device.</summary>
    public Guid Id { get; init; }

    /// <summary>Singleton owner account that approved this token.</summary>
    public int OwnerAccountId { get; init; } = OwnerAccount.SingletonId;

    /// <summary>Label identifying the browser or device instance.</summary>
    public required string Name { get; set; }

    /// <summary>32-byte SHA-256 digest of the raw bearer token.</summary>
    public required byte[] TokenHash { get; init; }

    /// <summary>Permission scopes granted to this token.</summary>
    public required string[] Scopes { get; set; }

    /// <summary>UTC timestamp when the token was issued.</summary>
    public DateTimeOffset CreatedAt { get; init; }

    /// <summary>UTC timestamp when the owner revoked this token, or <see langword="null" /> while active.</summary>
    public DateTimeOffset? RevokedAt { get; set; }
}
