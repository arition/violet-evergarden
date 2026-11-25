using Violet.Infrastructure.Authentication;
using Violet.Infrastructure.Persistence.Entities;

namespace Violet.Api;

/// <summary>Handles password sign-in and the optional second factor.</summary>
internal static class OwnerPasswordEndpoints
{
    /// <summary>Maps password login, second-factor verification and one-time TOTP enrollment.</summary>
    internal static void MapOwnerPassword(this RouteGroupBuilder routes)
    {
        routes.MapCredentialPost("/login", LoginAsync);
        routes.MapCredentialPost("/login/totp", VerifyLoginTotpAsync);
        routes.MapCredentialPost("/totp/start", StartTotpEnrollmentAsync);
        routes.MapCredentialPost("/totp/confirm", ConfirmTotpEnrollmentAsync);
    }

    /// <summary>Issues either a session or a browser-bound TOTP continuation after verifying the password.</summary>
    private static async Task<IResult> LoginAsync(HttpContext context, OwnerAuthStore store, OwnerAuthCeremonies ceremonies)
    {
        var credentials = await OwnerAuthEndpoints.ReadJsonAsync<OwnerPasswordProof>(context);
        var cancellationToken = context.RequestAborted;
        var owner = await VerifyPasswordAsync(store, credentials.Password, cancellationToken);
        if (owner is null)
        {
            return Results.Unauthorized();
        }

        await using var transaction = await store.BeginAsync(cancellationToken);
        var current = await store.LockOwnerAsync(cancellationToken);
        if (!HasSamePassword(current, owner))
        {
            return Results.Unauthorized();
        }
        if (current!.ProtectedTotpSecret is not null)
        {
            return ceremonies.Start(context, OwnerCeremony.TotpLogin, null, new TotpLoginProof(owner.PasskeyUserHandle))
                ? Results.Json(new { totpRequired = true }, statusCode: StatusCodes.Status202Accepted)
                : OwnerAuthEndpoints.TooManyCeremonies(context);
        }
        await store.IssueAsync(context, transaction, cancellationToken);
        return Results.NoContent();
    }

    /// <summary>Consumes the password proof and updates the TOTP step in the session-issuing transaction.</summary>
    private static async Task<IResult> VerifyLoginTotpAsync(HttpContext context, OwnerAuthStore store, OwnerAuthCeremonies ceremonies,
        OwnerTotp totp, TimeProvider clock)
    {
        var proof = ceremonies.Take<TotpLoginProof>(context, OwnerCeremony.TotpLogin);
        if (proof is null)
        {
            return Results.Unauthorized();
        }
        var request = await OwnerAuthEndpoints.ReadJsonAsync<TotpCode>(context);
        var cancellationToken = context.RequestAborted;
        await using var transaction = await store.BeginAsync(cancellationToken);
        var owner = await store.LockOwnerAsync(cancellationToken);
        if (owner?.ProtectedTotpSecret is null || owner.PasskeyUserHandle != proof.OwnerHandle ||
            !VerifyAndConsumeTotp(owner, totp, request.Code, clock.GetUtcNow()))
        {
            return Results.Unauthorized();
        }
        await store.IssueAsync(context, transaction, cancellationToken);
        return Results.NoContent();
    }

    /// <summary>Returns a new secret once, after verifying the password and the browser's live session.</summary>
    private static async Task<IResult> StartTotpEnrollmentAsync(HttpContext context, OwnerAuthStore store, OwnerAuthCeremonies ceremonies, OwnerTotp totp)
    {
        var cancellationToken = context.RequestAborted;
        var session = await store.FindSessionAsync(context, cancellationToken);
        if (session is null)
        {
            return Results.Unauthorized();
        }
        var request = await OwnerAuthEndpoints.ReadJsonAsync<OwnerPasswordProof>(context);
        var owner = await VerifyPasswordAsync(store, request.Password, cancellationToken);
        if (owner is null)
        {
            return Results.Unauthorized();
        }
        if (owner.ProtectedTotpSecret is not null)
        {
            return Results.Conflict();
        }
        var (base32Secret, protectedSecret) = totp.CreateSecret(owner.PasskeyUserHandle);
        return ceremonies.Start(context, OwnerCeremony.TotpEnrollment, session.Id, new TotpEnrollmentProof(owner.PasskeyUserHandle, protectedSecret))
            ? Results.Ok(new { secret = base32Secret }) : OwnerAuthEndpoints.TooManyCeremonies(context);
    }

    /// <summary>Enables TOTP only after a valid code from the same live session confirms the pending secret.</summary>
    private static async Task<IResult> ConfirmTotpEnrollmentAsync(HttpContext context, OwnerAuthStore store, OwnerAuthCeremonies ceremonies,
        OwnerTotp totp, TimeProvider clock)
    {
        var cancellationToken = context.RequestAborted;
        var session = await store.FindSessionAsync(context, cancellationToken);
        if (session is null || ceremonies.Take<TotpEnrollmentProof>(context, OwnerCeremony.TotpEnrollment, session.Id) is not { } proof)
        {
            return Results.Unauthorized();
        }
        var request = await OwnerAuthEndpoints.ReadJsonAsync<TotpCode>(context);
        await using var transaction = await store.BeginAsync(cancellationToken);
        var owner = await store.LockOwnerAsync(cancellationToken);
        if (owner is null || owner.PasskeyUserHandle != proof.OwnerHandle ||
            !await store.IsActiveLockedSessionAsync(context, session.Id, cancellationToken))
        {
            return Results.Unauthorized();
        }
        if (owner.ProtectedTotpSecret is not null)
        {
            return Results.Conflict();
        }
        if (totp.MatchStep(owner.PasskeyUserHandle, proof.ProtectedSecret, request.Code, lastStep: null, clock.GetUtcNow()) is not { } step)
        {
            return Results.Unauthorized();
        }
        owner.ProtectedTotpSecret = proof.ProtectedSecret;
        owner.LastTotpStep = step;
        await store.SaveAsync(transaction, cancellationToken);
        return Results.NoContent();
    }

    /// <summary>Reads the owner's credentials and verifies the Argon2id password without holding a write lock.</summary>
    internal static async Task<OwnerAccount?> VerifyPasswordAsync(OwnerAuthStore store, string? password, CancellationToken cancellationToken)
    {
        var owner = await store.FindOwnerAsync(cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        return owner is not null && OwnerBootstrapService.VerifyPassword(password, owner.PasswordHash) ? owner : null;
    }

    /// <summary>Checks that the credentials verified outside the transaction still belong to the same owner.</summary>
    internal static bool HasSamePassword(OwnerAccount? current, OwnerAccount verified) =>
        current?.PasskeyUserHandle == verified.PasskeyUserHandle && current.PasswordHash == verified.PasswordHash;

    /// <summary>Records the verified TOTP step on a locked owner row so two requests cannot use the same code.</summary>
    internal static bool VerifyAndConsumeTotp(OwnerAccount owner, OwnerTotp totp, string? code, DateTimeOffset now)
    {
        if (totp.MatchStep(owner.PasskeyUserHandle, owner.ProtectedTotpSecret!, code, owner.LastTotpStep, now) is not { } step)
        {
            return false;
        }
        owner.LastTotpStep = step;
        return true;
    }

    /// <summary>Server-side proof of the password stage of a two-factor login.</summary>
    private sealed record TotpLoginProof(Guid OwnerHandle);

    /// <summary>Pending encrypted enrollment secret, scoped to the current owner.</summary>
    private sealed record TotpEnrollmentProof(Guid OwnerHandle, byte[] ProtectedSecret);

    /// <summary>JSON payload containing a six-digit code as text, preserving leading zeroes.</summary>
    private sealed record TotpCode(string? Code);
}

/// <summary>Fresh password proof, with a TOTP code when the operation requires both factors.</summary>
internal sealed record OwnerPasswordProof(string? Password, string? TotpCode);
