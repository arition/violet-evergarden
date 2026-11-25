using System.Globalization;
using System.Net;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.HttpOverrides;

namespace Violet.Api;

/// <summary>Checks the configured browser origin and bounds authentication work per API process.</summary>
internal sealed class OwnerAuthAccess : IDisposable
{
    private const int ProcessAttemptLimit = 120;
    private static readonly TimeSpan AttemptWindow = TimeSpan.FromMinutes(1);
    private readonly Lock attemptGate = new();
    private readonly Dictionary<string, int> attemptsByIp = [];
    private readonly TimeProvider clock;
    private readonly int peerAttemptLimit;
    private long windowStarted;
    private int attemptsThisWindow;
    private readonly ConcurrencyLimiter inFlight = new(new ConcurrencyLimiterOptions { PermitLimit = 4 });

    /// <summary>Loads deployment settings and rejects automatic forwarding when auth is enabled.</summary>
    internal OwnerAuthAccess(IConfiguration configuration, TimeProvider clock)
    {
        var configuredOrigin = configuration["OwnerAuth:Origin"];
        if (configuredOrigin is not null)
        {
            if (!Uri.TryCreate(configuredOrigin, UriKind.Absolute, out var origin) || origin.Scheme != Uri.UriSchemeHttps ||
                origin.HostNameType != UriHostNameType.Dns || origin.IdnHost.Length > 253 || origin.IdnHost.EndsWith('.') ||
                origin.UserInfo.Length != 0 || origin.AbsolutePath != "/" || origin.Query.Length != 0 || origin.Fragment.Length != 0)
            {
                throw new InvalidOperationException("OwnerAuth:Origin must be an HTTPS origin with a DNS host and optional port.");
            }
            Origin = new UriBuilder(Uri.UriSchemeHttps, origin.IdnHost, origin.Port).Uri;
            if (configuredOrigin != CanonicalOrigin)
            {
                throw new InvalidOperationException("OwnerAuth:Origin must use the serialized browser origin, without a trailing slash or default port.");
            }
            if (string.Equals(configuration["ForwardedHeaders_Enabled"], "true", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException("Disable automatic ASP.NET Core forwarded headers to enable owner authentication.");
            }
            if (configuration["OwnerAuth:TrustedProxy"] is { } proxy)
            {
                if (!IPAddress.TryParse(proxy, out var address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any))
                {
                    throw new InvalidOperationException("OwnerAuth:TrustedProxy must be a single trusted proxy IP address.");
                }
                Forwarding = new ForwardedHeadersOptions
                {
                    ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto,
                    ForwardLimit = 1,
                    RequireHeaderSymmetry = true,
                };
                Forwarding.KnownIPNetworks.Clear();
                Forwarding.KnownProxies.Clear();
                Forwarding.KnownProxies.Add(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address);
            }
        }

        var attemptLimit = 10;
        if (Origin is not null && configuration["OwnerAuth:AttemptsPerMinute"] is { } configuredLimit &&
            (!int.TryParse(configuredLimit, NumberStyles.None, CultureInfo.InvariantCulture, out attemptLimit) || attemptLimit is < 2 or > 60))
        {
            throw new InvalidOperationException("OwnerAuth:AttemptsPerMinute must be an integer from 2 to 60.");
        }
        peerAttemptLimit = attemptLimit;
        this.clock = clock;
        windowStarted = clock.GetTimestamp();
    }

    /// <summary>The operator-configured origin, or null when browser auth is disabled.</summary>
    internal Uri? Origin { get; }

    /// <summary>The exact value sent in an HTTPS browser's Origin header.</summary>
    internal string CanonicalOrigin => Origin!.GetLeftPart(UriPartial.Authority);

    /// <summary>Forwarded headers configuration scoped to the owner browser auth routes.</summary>
    internal ForwardedHeadersOptions? Forwarding { get; }

    /// <summary>Rejects untrusted transport, alternate host names and cross-origin writes.</summary>
    internal bool IsAllowed(HttpRequest request)
    {
        if (!request.IsHttps || !string.Equals(request.Host.Host, Origin!.IdnHost, StringComparison.OrdinalIgnoreCase) ||
            (request.Host.Port ?? 443) != Origin.Port)
        {
            return false;
        }
        var origins = request.Headers.Origin;
        return HttpMethods.IsGet(request.Method) && origins.Count == 0 || origins.Count == 1 && origins[0] == CanonicalOrigin;
    }

    /// <summary>Admits a bounded number of requests before reading bodies or verifying credentials.</summary>
    internal async ValueTask<object?> LimitAsync(EndpointFilterInvocationContext invocation, EndpointFilterDelegate next, bool isCredentialAttempt)
    {
        var context = invocation.HttpContext;
        using var concurrency = inFlight.AttemptAcquire();
        if (!concurrency.IsAcquired)
        {
            return OwnerAuthResponses.TooManyRequests(context, concurrency);
        }
        if (!isCredentialAttempt)
        {
            return await next(invocation);
        }

        var ip = context.Connection.RemoteIpAddress;
        if (ip?.IsIPv4MappedToIPv6 == true)
        {
            ip = ip.MapToIPv4();
        }
        return TryAdmitAttempt(ip?.ToString() ?? "unknown", out var retryAfter)
            ? await next(invocation) : OwnerAuthResponses.TooManyRequests(context, retryAfter);
    }

    /// <inheritdoc />
    public void Dispose() => inFlight.Dispose();

    /// <summary>Bounds both total admitted work and IP bucket allocation without counting rejected guesses twice.</summary>
    private bool TryAdmitAttempt(string ip, out TimeSpan retryAfter)
    {
        lock (attemptGate)
        {
            var now = clock.GetTimestamp();
            var elapsed = clock.GetElapsedTime(windowStarted, now);
            if (elapsed >= AttemptWindow)
            {
                windowStarted = now;
                elapsed = TimeSpan.Zero;
                attemptsThisWindow = 0;
                attemptsByIp.Clear();
            }
            retryAfter = AttemptWindow - elapsed;
            var attempts = attemptsByIp.GetValueOrDefault(ip);
            if (attemptsThisWindow >= ProcessAttemptLimit || attempts >= peerAttemptLimit)
            {
                return false;
            }
            attemptsByIp[ip] = attempts + 1;
            attemptsThisWindow++;
            return true;
        }
    }
}
