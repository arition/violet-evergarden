namespace Violet.Api;

/// <summary>Keeps short-lived, single-use authentication state tied to the browser and ceremony.</summary>
internal sealed class OwnerAuthCeremonies(TimeProvider clock)
{
    internal static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(3);
    private const int MaxPendingPerKind = 128;
    private readonly Lock gate = new();
    private readonly Dictionary<(OwnerCeremony Kind, string TokenDigest), Entry> pending = [];
    private readonly Dictionary<OwnerCeremony, int> pendingCountByKind = [];

    /// <summary>Stores options or a continuation and places its lookup token in an HttpOnly cookie.</summary>
    internal bool Start(HttpContext context, OwnerCeremony kind, Guid? sessionId, object state)
    {
        var cookieName = CookieName(kind);
        var previousDigest = OwnerAuthCookies.HashToken(context.Request.Cookies[cookieName]);
        var (token, digest) = OwnerAuthCookies.CreateToken();
        lock (gate)
        {
            var now = clock.GetTimestamp();
            foreach (var (key, entry) in pending)
            {
                if (clock.GetElapsedTime(entry.IssuedAt, now) >= Lifetime)
                {
                    RemoveEntry(key);
                }
            }
            if (previousDigest is not null)
            {
                RemoveEntry((kind, Convert.ToHexString(previousDigest)));
            }
            var activeCount = pendingCountByKind.GetValueOrDefault(kind);
            if (activeCount >= MaxPendingPerKind)
            {
                return false;
            }
            pending.Add((kind, Convert.ToHexString(digest)), new Entry(sessionId, state, now));
            pendingCountByKind[kind] = activeCount + 1;
        }
        OwnerAuthCookies.Append(context, cookieName, token, Lifetime);
        return true;
    }

    /// <summary>Consumes the browser's matching state before letting the caller verify a response.</summary>
    internal T? Take<T>(HttpContext context, OwnerCeremony kind, Guid? sessionId = null) where T : class
    {
        var cookieName = CookieName(kind);
        var digest = OwnerAuthCookies.HashToken(context.Request.Cookies[cookieName]);
        if (context.Request.Cookies.ContainsKey(cookieName))
        {
            OwnerAuthCookies.Clear(context, cookieName);
        }
        if (digest is null)
        {
            return null;
        }
        var key = (kind, Convert.ToHexString(digest));
        lock (gate)
        {
            if (pending.TryGetValue(key, out var entry) && entry.SessionId == sessionId)
            {
                RemoveEntry(key);
                return clock.GetElapsedTime(entry.IssuedAt) < Lifetime ? (T)entry.State : null;
            }
        }
        return null;
    }

    /// <summary>Removes a pending ceremony entry and decrements its per-kind quota counter.</summary>
    private void RemoveEntry((OwnerCeremony Kind, string TokenDigest) key)
    {
        if (pending.Remove(key))
        {
            var remaining = pendingCountByKind[key.Kind] - 1;
            if (remaining == 0)
            {
                pendingCountByKind.Remove(key.Kind);
            }
            else
            {
                pendingCountByKind[key.Kind] = remaining;
            }
        }
    }

    /// <summary>Uses separate cookies so one type of ceremony cannot finish another.</summary>
    private static string CookieName(OwnerCeremony kind) => kind switch
    {
        OwnerCeremony.TotpLogin => "__Host-violet_totp_login",
        OwnerCeremony.TotpEnrollment => "__Host-violet_totp_setup",
        OwnerCeremony.PasskeyRegistration => "__Host-violet_passkey_registration",
        OwnerCeremony.PasskeyAssertion => "__Host-violet_passkey_assertion",
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    /// <summary>Server-owned state, optionally tied to an existing session.</summary>
    private sealed record Entry(Guid? SessionId, object State, long IssuedAt);
}

/// <summary>Actions that must finish in the same browser that started them.</summary>
internal enum OwnerCeremony
{
    /// <summary>Second-factor TOTP continuation after password verification.</summary>
    TotpLogin,

    /// <summary>Initial TOTP secret confirmation bound to an active session.</summary>
    TotpEnrollment,

    /// <summary>WebAuthn attestation options bound to an active session and fresh reauthentication.</summary>
    PasskeyRegistration,

    /// <summary>WebAuthn discoverable assertion challenge prior to sign-in.</summary>
    PasskeyAssertion,
}
