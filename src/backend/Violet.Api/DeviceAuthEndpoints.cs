namespace Violet.Api;

/// <summary>Maps the extension pairing steps and session-only device management under owner auth.</summary>
internal static class DeviceAuthEndpoints
{
    /// <summary>Registers independent requester and owner operations with their respective auth policies.</summary>
    internal static void MapDeviceAuth(this RouteGroupBuilder auth)
    {
        var routes = auth.MapGroup("/devices");
        routes.MapExtensionPairingPost("/pair-request", StartAsync);
        routes.MapCredentialPost("/pair-approve", ApproveAsync);
        routes.MapExtensionPairingPost("/pair-exchange", ExchangeAsync);
        routes.MapCredentialPost("/token", IssueAsync);
        routes.MapGet("", ListAsync);
        routes.MapPost("/{id:guid}/revoke", RevokeAsync);
    }

    /// <summary>Creates a time-limited approval code and a separate proof for the initiating extension.</summary>
    private static async Task<IResult> StartAsync(HttpContext context, DevicePairings pairings)
    {
        var request = await OwnerAuthEndpoints.ReadJsonAsync<DeviceNameRequest>(context);
        if (ReadName(request) is not { } name)
        {
            return Results.BadRequest();
        }
        return pairings.Start(name) is { } challenge ? Results.Ok(challenge) : OwnerAuthResponses.TooManyRequests(context, DevicePairings.Lifetime);
    }

    /// <summary>Approves the presented code while the browser's owner session is active.</summary>
    private static async Task<IResult> ApproveAsync(HttpContext context, OwnerAuthStore owner, DevicePairings pairings)
    {
        var request = await OwnerAuthEndpoints.ReadJsonAsync<ApproveRequest>(context);
        var cancellationToken = context.RequestAborted;
        await using var transaction = await owner.BeginAsync(cancellationToken);
        if (await owner.FindSessionAsync(context, cancellationToken, shouldLockRow: true) is null)
        {
            return Results.Unauthorized();
        }
        return pairings.Approve(request.ApprovalCode) ? Results.NoContent() : Results.NotFound();
    }

    /// <summary>Exchanges an approved requester proof once without using any browser session.</summary>
    private static async Task<IResult> ExchangeAsync(HttpContext context, DevicePairings pairings, DeviceTokenStore tokens)
    {
        var request = await OwnerAuthEndpoints.ReadJsonAsync<ExchangeRequest>(context);
        var (approvedName, isPending) = pairings.Take(request.RequesterProof);
        if (approvedName is not null)
        {
            return Results.Ok(await tokens.IssueAsync(approvedName, context.RequestAborted));
        }
        return isPending ? Results.StatusCode(StatusCodes.Status202Accepted) : Results.Unauthorized();
    }

    /// <summary>Creates a named token for the owner to transfer manually to an extension.</summary>
    private static async Task<IResult> IssueAsync(HttpContext context, OwnerAuthStore owner, DeviceTokenStore tokens)
    {
        var request = await OwnerAuthEndpoints.ReadJsonAsync<DeviceNameRequest>(context);
        if (ReadName(request) is not { } name)
        {
            return Results.BadRequest();
        }
        var cancellationToken = context.RequestAborted;
        await using var transaction = await owner.BeginAsync(cancellationToken);
        if (await owner.FindSessionAsync(context, cancellationToken, shouldLockRow: true) is null)
        {
            return Results.Unauthorized();
        }
        var grant = await tokens.IssueAsync(name, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return Results.Ok(grant);
    }

    /// <summary>Lists device metadata only for an active owner session.</summary>
    private static async Task<IResult> ListAsync(HttpContext context, OwnerAuthStore owner, DeviceTokenStore tokens) =>
        await owner.FindSessionAsync(context, context.RequestAborted) is not null
            ? Results.Ok(await tokens.ListAsync(context.RequestAborted)) : Results.Unauthorized();

    /// <summary>Commits revocation before confirming it to the active owner session.</summary>
    private static async Task<IResult> RevokeAsync(Guid id, HttpContext context, OwnerAuthStore owner, DeviceTokenStore tokens)
    {
        var cancellationToken = context.RequestAborted;
        await using var transaction = await owner.BeginAsync(cancellationToken);
        if (await owner.FindSessionAsync(context, cancellationToken, shouldLockRow: true) is null)
        {
            return Results.Unauthorized();
        }
        if (await tokens.RevokeAsync(id, cancellationToken) == 0)
        {
            return Results.NotFound();
        }
        await transaction.CommitAsync(cancellationToken);
        return Results.NoContent();
    }

    /// <summary>Trims the display name and rejects empty, oversized or control-character labels.</summary>
    private static string? ReadName(DeviceNameRequest request) =>
        request.Name?.Trim() is { Length: > 0 and <= 128 } name && !name.Any(char.IsControl) ? name : null;

    /// <summary>The display name of a proposed device or manually issued token.</summary>
    private sealed record DeviceNameRequest(string? Name);

    /// <summary>The code the owner receives from the requesting extension.</summary>
    private sealed record ApproveRequest(string? ApprovalCode);

    /// <summary>The proof held by the extension and never shared with the approval page.</summary>
    private sealed record ExchangeRequest(string? RequesterProof);
}
