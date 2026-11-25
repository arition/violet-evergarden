using Microsoft.EntityFrameworkCore;
using Violet.Infrastructure.Persistence;
using Violet.Infrastructure.Persistence.Entities;

namespace Violet.Api;

/// <summary>Issues capture-only device tokens and checks their current scope and revocation in PostgreSQL.</summary>
internal sealed class DeviceTokenStore(VioletDbContext db, TimeProvider clock)
{
    private const string CaptureScope = "capture";

    /// <summary>Persists a token digest and returns the bearer once, to the issuing request.</summary>
    internal async Task<DeviceTokenGrant> IssueAsync(string name, CancellationToken cancellationToken)
    {
        var (token, digest) = AuthTokens.Create(AuthTokens.DevicePrefix);
        var device = new DeviceToken
        {
            Id = Guid.NewGuid(),
            Name = name,
            TokenHash = digest,
            Scopes = [CaptureScope],
            CreatedAt = clock.GetUtcNow(),
        };
        db.DeviceTokens.Add(device);
        await db.SaveChangesAsync(cancellationToken);
        return new DeviceTokenGrant(new DeviceTokenSummary(device.Id, device.Name, device.Scopes, device.CreatedAt, device.RevokedAt), token);
    }

    /// <summary>Lists only the owner's device metadata, with no digest or bearer value.</summary>
    internal Task<DeviceTokenSummary[]> ListAsync(CancellationToken cancellationToken) => db.DeviceTokens
        .AsNoTracking()
        .Where(device => device.OwnerAccountId == OwnerAccount.SingletonId)
        .OrderByDescending(device => device.CreatedAt).ThenBy(device => device.Id)
        .Select(device => new DeviceTokenSummary(device.Id, device.Name, device.Scopes, device.CreatedAt, device.RevokedAt))
        .ToArrayAsync(cancellationToken);

    /// <summary>Revokes a single active device without modifying any other credential.</summary>
    internal Task<int> RevokeAsync(Guid id, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        return db.DeviceTokens.Where(device => device.Id == id && device.OwnerAccountId == OwnerAccount.SingletonId && device.RevokedAt == null)
            .ExecuteUpdateAsync(setters => setters.SetProperty(device => device.RevokedAt, now), cancellationToken);
    }

    /// <summary>Reads live state for every request so a committed revocation takes effect on the next request.</summary>
    internal Task<bool> CanCaptureAsync(byte[] digest, CancellationToken cancellationToken) => db.DeviceTokens.AnyAsync(device =>
        device.TokenHash == digest && device.OwnerAccountId == OwnerAccount.SingletonId && device.RevokedAt == null &&
        device.Scopes.Contains(CaptureScope), cancellationToken);
}

/// <summary>Device metadata an owner can view without reading its credential.</summary>
internal sealed record DeviceTokenSummary(Guid Id, string Name, string[] Scopes, DateTimeOffset CreatedAt, DateTimeOffset? RevokedAt);

/// <summary>Device metadata and its bearer, returned only by manual issuance or successful exchange.</summary>
internal sealed record DeviceTokenGrant(DeviceTokenSummary Device, string Token);
