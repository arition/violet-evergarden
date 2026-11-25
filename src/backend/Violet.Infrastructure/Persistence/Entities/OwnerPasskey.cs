namespace Violet.Infrastructure.Persistence.Entities;

/// <summary>A discoverable WebAuthn credential registered by the owner.</summary>
public sealed class OwnerPasskey
{
    /// <summary>Relying-party ID used at registration.</summary>
    public required string RpId { get; init; }

    /// <summary>Credential ID assigned by the authenticator.</summary>
    public required byte[] CredentialId { get; init; }

    /// <summary>Owner who registered the credential.</summary>
    public int OwnerAccountId { get; init; } = OwnerAccount.SingletonId;

    /// <summary>COSE-encoded credential public key.</summary>
    public required byte[] PublicKey { get; init; }

    /// <summary>Last verified signature counter; zero is valid for authenticators without a counter.</summary>
    public long SignCount { get; set; }

    /// <summary>UTC timestamp of successful registration.</summary>
    public DateTimeOffset CreatedAt { get; init; }
}
