namespace Violet.Api;

/// <summary>Keeps a bounded set of short-lived pairings in the API process that received them.</summary>
internal sealed class DevicePairings(TimeProvider clock)
{
    internal static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);
    private const int MaxPending = 128;
    private readonly Lock gate = new();
    private readonly Dictionary<string, PendingPairing> pendingByProofHash = [];
    private readonly Dictionary<string, PendingPairing> pendingByApprovalHash = [];

    /// <summary>Returns independent values for owner approval and for the extension's later exchange.</summary>
    internal PairingChallenge? Start(string name)
    {
        lock (gate)
        {
            var now = clock.GetTimestamp();
            foreach (var (_, existing) in pendingByProofHash)
            {
                if (clock.GetElapsedTime(existing.StartedAt, now) >= Lifetime)
                {
                    Remove(existing);
                }
            }
            if (pendingByProofHash.Count >= MaxPending)
            {
                return null;
            }

            var (approvalCode, approvalDigest) = AuthTokens.Create();
            var (requesterProof, proofDigest) = AuthTokens.Create();
            var approvalHash = Convert.ToHexString(approvalDigest);
            var proofHash = Convert.ToHexString(proofDigest);
            var entry = new PendingPairing(name, proofHash, approvalHash, now);
            pendingByProofHash.Add(proofHash, entry);
            pendingByApprovalHash.Add(approvalHash, entry);
            return new PairingChallenge(approvalCode, requesterProof, clock.GetUtcNow().Add(Lifetime));
        }
    }

    /// <summary>Approves a live request using its approval code without revealing the exchange proof.</summary>
    internal bool Approve(string? approvalCode)
    {
        if (AuthTokens.Hash(approvalCode) is not { } digest)
        {
            return false;
        }
        var approvalHash = Convert.ToHexString(digest);
        lock (gate)
        {
            if (!pendingByApprovalHash.TryGetValue(approvalHash, out var entry))
            {
                return false;
            }
            if (clock.GetElapsedTime(entry.StartedAt) >= Lifetime)
            {
                Remove(entry);
                return false;
            }
            if (entry.IsApproved)
            {
                return false;
            }
            entry.IsApproved = true;
            return true;
        }
    }

    /// <summary>Lets the requester poll before approval and claim an approved pairing at most once.</summary>
    internal (string? ApprovedName, bool IsPending) Take(string? requesterProof)
    {
        if (AuthTokens.Hash(requesterProof) is not { } digest)
        {
            return (null, false);
        }
        var proofHash = Convert.ToHexString(digest);
        lock (gate)
        {
            if (!pendingByProofHash.TryGetValue(proofHash, out var entry))
            {
                return (null, false);
            }
            if (clock.GetElapsedTime(entry.StartedAt) >= Lifetime)
            {
                Remove(entry);
                return (null, false);
            }
            if (!entry.IsApproved)
            {
                return (null, true);
            }

            // Remove before issuing a token so even simultaneous exchanges cannot both succeed.
            Remove(entry);
            return (entry.Name, false);
        }
    }

    /// <summary>Removes a pending pairing from both proof and approval indexes.</summary>
    private void Remove(PendingPairing entry)
    {
        pendingByProofHash.Remove(entry.ProofHash);
        pendingByApprovalHash.Remove(entry.ApprovalHash);
    }

    /// <summary>Stores only credential digests for both approval and one-time exchange lookup.</summary>
    private sealed record PendingPairing(string Name, string ProofHash, string ApprovalHash, long StartedAt)
    {
        internal bool IsApproved { get; set; }
    }
}

/// <summary>The pairing values returned once, with no device token until approval and exchange.</summary>
internal sealed record PairingChallenge(string ApprovalCode, string RequesterProof, DateTimeOffset ExpiresAt);
