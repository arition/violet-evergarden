using System.Security.Cryptography;
using System.Text.Json;
using Fido2NetLib;
using Fido2NetLib.Exceptions;
using Fido2NetLib.Objects;
using Microsoft.EntityFrameworkCore;
using Violet.Infrastructure.Persistence;
using Violet.Infrastructure.Persistence.Entities;

namespace Violet.Api;

/// <summary>Registers discoverable, user-verifying passkeys and uses them for passwordless sign-in.</summary>
internal static class OwnerPasskeyEndpoints
{
    private const int MaxPasskeys = 16;
    private const int MaxCredentialIdLength = 1023;

    /// <summary>Separates the options and verification steps of each WebAuthn ceremony.</summary>
    internal static void MapOwnerPasskeys(this RouteGroupBuilder routes)
    {
        routes.MapCredentialPost("/passkey/register/options", RegistrationOptionsAsync);
        routes.MapCredentialPost("/passkey/register/verify", RegisterAsync, OwnerAuthEndpoints.WebAuthnBodyLimitBytes);
        routes.MapCredentialPost("/passkey/assert/options", AssertionOptions);
        routes.MapCredentialPost("/passkey/assert/verify", AssertAsync, OwnerAuthEndpoints.WebAuthnBodyLimitBytes);
    }

    /// <summary>Requires a live session and fresh password and TOTP proof before issuing registration options.</summary>
    private static async Task<IResult> RegistrationOptionsAsync(HttpContext context, OwnerAuthStore store, VioletDbContext db,
        OwnerAuthAccess access, OwnerAuthCeremonies ceremonies, IFido2 fido, OwnerTotp totp, TimeProvider clock)
    {
        var cancellationToken = context.RequestAborted;
        var session = await store.FindSessionAsync(context, cancellationToken);
        if (session is null)
        {
            return Results.Unauthorized();
        }
        var request = await OwnerAuthEndpoints.ReadJsonAsync<OwnerPasswordProof>(context);
        var verifiedOwner = await OwnerPasswordEndpoints.VerifyPasswordAsync(store, request.Password, cancellationToken);
        if (verifiedOwner is null)
        {
            return Results.Unauthorized();
        }
        await using var transaction = await store.BeginAsync(cancellationToken);
        var owner = await store.LockOwnerAsync(cancellationToken);
        if (!OwnerPasswordEndpoints.HasSamePassword(owner, verifiedOwner) ||
            !await store.IsActiveLockedSessionAsync(context, session.Id, cancellationToken))
        {
            return Results.Unauthorized();
        }
        var isTotpEnabled = owner!.ProtectedTotpSecret is not null;
        if (isTotpEnabled && !OwnerPasswordEndpoints.VerifyAndConsumeTotp(owner, totp, request.TotpCode, clock.GetUtcNow()))
        {
            return Results.Unauthorized();
        }
        var registeredPasskeys = await db.OwnerPasskeys.AsNoTracking().ToListAsync(cancellationToken);
        if (registeredPasskeys.Count >= MaxPasskeys)
        {
            return Results.Conflict();
        }
        var rpId = access.Origin!.IdnHost;
        var options = fido.RequestNewCredential(new RequestNewCredentialParams
        {
            User = new Fido2User { Id = owner.PasskeyUserHandle.ToByteArray(), Name = "owner", DisplayName = "Violet Owner" },
            ExcludeCredentials = registeredPasskeys.Where(passkey => passkey.RpId == rpId)
                .Select(passkey => new PublicKeyCredentialDescriptor(passkey.CredentialId)).ToArray(),
            AuthenticatorSelection = new AuthenticatorSelection
            {
                ResidentKey = ResidentKeyRequirement.Required,
                UserVerification = UserVerificationRequirement.Required,
            },
            AttestationPreference = AttestationConveyancePreference.None,
        });
        await store.SaveAsync(transaction, cancellationToken);
        return ceremonies.Start(context, OwnerCeremony.PasskeyRegistration, session.Id, new RegistrationProof(options, isTotpEnabled))
            ? Results.Text(options.ToJson(), "application/json") : OwnerAuthEndpoints.TooManyCeremonies(context);
    }

    /// <summary>Consumes registration state, verifies attestation and stores only the credential's public material.</summary>
    private static async Task<IResult> RegisterAsync(HttpContext context, OwnerAuthStore store, VioletDbContext db,
        OwnerAuthAccess access, OwnerAuthCeremonies ceremonies, IFido2 fido, TimeProvider clock)
    {
        var cancellationToken = context.RequestAborted;
        var session = await store.FindSessionAsync(context, cancellationToken);
        if (session is null || ceremonies.Take<RegistrationProof>(context, OwnerCeremony.PasskeyRegistration, session.Id) is not { } proof)
        {
            return Results.Unauthorized();
        }
        var response = await OwnerAuthEndpoints.ReadJsonAsync<AuthenticatorAttestationRawResponse>(context, OwnerAuthEndpoints.WebAuthnBodyLimitBytes);
        if (response.RawId is not { Length: > 0 and <= MaxCredentialIdLength } || !MatchesClientOrigin(response.Response?.ClientDataJson, access))
        {
            return Results.Unauthorized();
        }
        await using var transaction = await store.BeginAsync(cancellationToken);
        var owner = await store.LockOwnerAsync(cancellationToken);
        if (owner is null || !proof.Options.User.Id.AsSpan().SequenceEqual(owner.PasskeyUserHandle.ToByteArray()) ||
            proof.IsTotpEnabled != (owner.ProtectedTotpSecret is not null) ||
            !await store.IsActiveLockedSessionAsync(context, session.Id, cancellationToken))
        {
            return Results.Unauthorized();
        }
        if (await db.OwnerPasskeys.CountAsync(cancellationToken) >= MaxPasskeys)
        {
            return Results.Conflict();
        }
        var rpId = access.Origin!.IdnHost;
        RegisteredPublicKeyCredential credential;
        try
        {
            credential = await fido.MakeNewCredentialAsync(new MakeNewCredentialParams
            {
                AttestationResponse = response,
                OriginalOptions = proof.Options,
                IsCredentialIdUniqueToUserCallback = async (candidate, token) =>
                    !await db.OwnerPasskeys.AnyAsync(x => x.RpId == rpId && x.CredentialId == candidate.CredentialId, token),
            }, cancellationToken);
        }
        catch (Exception exception) when (IsInvalidWebAuthnResponse(exception))
        {
            return Results.Unauthorized();
        }
        db.OwnerPasskeys.Add(new OwnerPasskey
        {
            RpId = rpId,
            CredentialId = credential.Id,
            PublicKey = credential.PublicKey,
            SignCount = credential.SignCount,
            CreatedAt = clock.GetUtcNow(),
        });
        await store.SaveAsync(transaction, cancellationToken);
        return Results.NoContent();
    }

    /// <summary>Starts a discoverable assertion without exposing any owner credential IDs.</summary>
    private static IResult AssertionOptions(HttpContext context, IFido2 fido, OwnerAuthCeremonies ceremonies)
    {
        var options = fido.GetAssertionOptions(new GetAssertionOptionsParams { UserVerification = UserVerificationRequirement.Required });
        return ceremonies.Start(context, OwnerCeremony.PasskeyAssertion, null, options)
            ? Results.Text(options.ToJson(), "application/json") : OwnerAuthEndpoints.TooManyCeremonies(context);
    }

    /// <summary>Verifies a discoverable assertion and updates its counter before issuing a session.</summary>
    private static async Task<IResult> AssertAsync(HttpContext context, OwnerAuthStore store, VioletDbContext db, OwnerAuthAccess access,
        OwnerAuthCeremonies ceremonies, IFido2 fido)
    {
        var options = ceremonies.Take<AssertionOptions>(context, OwnerCeremony.PasskeyAssertion);
        if (options is null)
        {
            return Results.Unauthorized();
        }
        var response = await OwnerAuthEndpoints.ReadJsonAsync<AuthenticatorAssertionRawResponse>(context, OwnerAuthEndpoints.WebAuthnBodyLimitBytes);
        if (response.RawId is not { Length: > 0 and <= MaxCredentialIdLength } || response.Response?.UserHandle is not { Length: 16 } ||
            !MatchesClientOrigin(response.Response.ClientDataJson, access))
        {
            return Results.Unauthorized();
        }
        var cancellationToken = context.RequestAborted;
        await using var transaction = await store.BeginAsync(cancellationToken);
        var owner = await store.LockOwnerAsync(cancellationToken);
        var rpId = access.Origin!.IdnHost;
        var passkey = await db.OwnerPasskeys.SingleOrDefaultAsync(x => x.RpId == rpId && x.CredentialId == response.RawId, cancellationToken);
        if (owner is null || passkey is null || passkey.OwnerAccountId != owner.Id)
        {
            return Results.Unauthorized();
        }
        try
        {
            var result = await fido.MakeAssertionAsync(new MakeAssertionParams
            {
                AssertionResponse = response,
                OriginalOptions = options,
                StoredPublicKey = passkey.PublicKey,
                StoredSignatureCounter = (uint)passkey.SignCount,
                IsUserHandleOwnerOfCredentialIdCallback = (candidate, _) => Task.FromResult(
                    candidate.UserHandle.AsSpan().SequenceEqual(owner.PasskeyUserHandle.ToByteArray()) &&
                    candidate.CredentialId.AsSpan().SequenceEqual(passkey.CredentialId)),
            }, cancellationToken);
            passkey.SignCount = result.SignCount;
        }
        catch (Exception exception) when (IsInvalidWebAuthnResponse(exception))
        {
            return Results.Unauthorized();
        }
        await store.IssueAsync(context, transaction, cancellationToken);
        return Results.NoContent();
    }

    /// <summary>Requires the exact configured client-data origin before the library's normalized origin check.</summary>
    private static bool MatchesClientOrigin(byte[]? clientData, OwnerAuthAccess access)
    {
        if (clientData is not { Length: > 0 })
        {
            return false;
        }
        using var json = JsonDocument.Parse(clientData);
        return json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("origin", out var origin) &&
            origin.ValueKind == JsonValueKind.String && origin.GetString() == access.CanonicalOrigin;
    }

    /// <summary>Treats invalid cryptographic material as bad credentials without surfacing verifier diagnostics.</summary>
    private static bool IsInvalidWebAuthnResponse(Exception exception) =>
        exception is Fido2VerificationException or ArgumentException or FormatException or CryptographicException;

    /// <summary>Registration options and the TOTP policy under which reauthentication succeeded.</summary>
    private sealed record RegistrationProof(CredentialCreateOptions Options, bool IsTotpEnabled);
}
