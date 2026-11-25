using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Violet.Infrastructure.Persistence;
using Violet.Infrastructure.Persistence.Entities;

namespace Violet.Api;

/// <summary>Reads and writes the single owner's browser credentials and sessions.</summary>
internal sealed class OwnerAuthStore(VioletDbContext db, TimeProvider clock)
{
    /// <summary>Starts the transaction required when locking credentials or issuing a session.</summary>
    internal Task<IDbContextTransaction> BeginAsync(CancellationToken cancellationToken) => db.Database.BeginTransactionAsync(cancellationToken);

    /// <summary>Reads credentials without locking the row during password hashing.</summary>
    internal Task<OwnerAccount?> FindOwnerAsync(CancellationToken cancellationToken) => db.OwnerAccounts.AsNoTracking().SingleOrDefaultAsync(cancellationToken);

    /// <summary>Serializes credential changes and replay checks across API processes.</summary>
    internal Task<OwnerAccount?> LockOwnerAsync(CancellationToken cancellationToken) =>
        db.OwnerAccounts.FromSqlRaw("SELECT * FROM owner_account FOR UPDATE").SingleOrDefaultAsync(cancellationToken);

    /// <summary>Finds the session denoted by a well-formed cookie when it has not expired or been revoked.</summary>
    internal async Task<Session?> FindSessionAsync(HttpContext context, CancellationToken cancellationToken, bool shouldLockRow = false)
    {
        var token = context.Request.Cookies[OwnerAuthCookies.Session];
        var digest = AuthTokens.Hash(token);
        Session? session = null;
        if (digest is not null)
        {
            // Authenticated credential changes lock the session so logout cannot race their authorization check.
            var query = shouldLockRow
                ? db.Sessions.FromSql($"SELECT * FROM sessions WHERE token_hash = {digest} FOR UPDATE")
                : db.Sessions.Where(x => x.TokenHash == digest);
            session = await query.AsNoTracking().SingleOrDefaultAsync(cancellationToken);
            if (session?.RevokedAt is not null || session?.ExpiresAt <= clock.GetUtcNow())
            {
                session = null;
            }
        }
        if (session is null && token is not null)
        {
            OwnerAuthCookies.Clear(context, OwnerAuthCookies.Session);
        }
        return session;
    }

    /// <summary>Rechecks an already authenticated stream without changing cookies on a started response.</summary>
    internal Task<bool> IsActiveSessionAsync(Guid sessionId, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        return db.Sessions.AnyAsync(session => session.Id == sessionId && session.RevokedAt == null && session.ExpiresAt > now,
            cancellationToken);
    }

    /// <summary>Checks inside an active transaction that the browser's session is still unrevoked, locking the row.</summary>
    internal async Task<bool> IsActiveLockedSessionAsync(HttpContext context, Guid expectedSessionId, CancellationToken cancellationToken) =>
        await FindSessionAsync(context, cancellationToken, shouldLockRow: true) is { } active && active.Id == expectedSessionId;

    /// <summary>Revokes a session by its current token, leaving other clients signed in.</summary>
    internal Task<int> RevokeAsync(HttpContext context, CancellationToken cancellationToken)
    {
        var digest = AuthTokens.Hash(context.Request.Cookies[OwnerAuthCookies.Session]);
        var now = clock.GetUtcNow();
        return digest is null ? Task.FromResult(0) : db.Sessions
            .Where(x => x.TokenHash == digest && x.RevokedAt == null && x.ExpiresAt > now)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.RevokedAt, now), cancellationToken);
    }

    /// <summary>Commits tracked credential changes before returning success.</summary>
    internal async Task SaveAsync(IDbContextTransaction transaction, CancellationToken cancellationToken)
    {
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>Rotates any presented cookie, commits the new session, then sends its token to the browser.</summary>
    internal async Task IssueAsync(HttpContext context, IDbContextTransaction transaction, CancellationToken cancellationToken)
    {
        await RevokeAsync(context, cancellationToken);
        var (token, digest) = AuthTokens.Create();
        var now = clock.GetUtcNow();
        await db.Sessions.Where(x => x.ExpiresAt <= now).ExecuteDeleteAsync(cancellationToken);
        db.Sessions.Add(Session.Create(digest, now));
        await SaveAsync(transaction, cancellationToken);
        OwnerAuthCookies.Append(context, OwnerAuthCookies.Session, token);
    }
}
