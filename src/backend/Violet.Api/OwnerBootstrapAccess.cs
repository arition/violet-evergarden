using System.Buffers;
using System.Net;
using System.Security.Cryptography;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.HttpOverrides;

namespace Violet.Api;

/// <summary>Holds the operator's setup authorization and per-process request limits.</summary>
internal sealed class OwnerBootstrapAccess : IDisposable
{
    internal const string TokenHeader = "X-Violet-Setup-Token";
    private const int TokenBytes = 32;
    private readonly byte[]? tokenDigest;
    private volatile bool isComplete;

    /// <summary>Loads deployment settings once so setup access cannot change during a request.</summary>
    internal OwnerBootstrapAccess(IConfiguration configuration)
    {
        var token = configuration["OwnerBootstrap:SetupToken"];
        if (token is not null)
        {
            Forwarding = ReadForwarding(configuration);
        }
        tokenDigest = ReadTokenDigest(token);
        AuthorizedAttempts = CreateRateLimiter();
        FailedTokenAttempts = CreateRateLimiter();
        ConcurrentAttempts = new ConcurrencyLimiter(new ConcurrencyLimiterOptions { PermitLimit = 4 });
    }

    /// <summary>Validates the operator's token without including it in configuration errors.</summary>
    private static byte[]? ReadTokenDigest(string? token)
    {
        if (token is null)
        {
            return null;
        }

        Span<byte> bytes = stackalloc byte[TokenBytes];
        try
        {
            if (!TryDecodeToken(token, bytes))
            {
                throw new InvalidOperationException("OwnerBootstrap:SetupToken must be 32 random bytes encoded as 64 hexadecimal characters.");
            }
            return SHA256.HashData(bytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    /// <summary>Reads the single trusted TLS proxy, if configured.</summary>
    private static ForwardedHeadersOptions? ReadForwarding(IConfiguration configuration)
    {
        // The automatic mode trusts any peer. Setup may only accept a forwarded scheme from a named proxy.
        if (string.Equals(configuration["ForwardedHeaders_Enabled"], "true", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Disable automatic ASP.NET Core forwarded headers to enable interactive owner setup.");
        }
        if (configuration["OwnerBootstrap:TrustedProxy"] is { } proxy)
        {
            if (!IPAddress.TryParse(proxy, out var address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any))
            {
                throw new InvalidOperationException("OwnerBootstrap:TrustedProxy must be a single trusted proxy IP address.");
            }
            var forwarding = new ForwardedHeadersOptions { ForwardedHeaders = ForwardedHeaders.XForwardedProto, ForwardLimit = 1 };
            forwarding.KnownIPNetworks.Clear();
            forwarding.KnownProxies.Clear();
            forwarding.KnownProxies.Add(address);
            return forwarding;
        }
        return null;
    }

    /// <summary>Limits authorized setup requests before they touch storage or read a body.</summary>
    internal FixedWindowRateLimiter AuthorizedAttempts { get; }

    /// <summary>Caps in-flight setup work without queuing requests or delaying the startup seed.</summary>
    internal ConcurrencyLimiter ConcurrentAttempts { get; }

    /// <summary>Limits failed token attempts separately so they cannot spend the operator's quota.</summary>
    internal FixedWindowRateLimiter FailedTokenAttempts { get; }

    /// <summary>Whether this host has confirmed the durable setup lock.</summary>
    internal bool IsComplete => isComplete;

    /// <summary>Remembers a committed setup so later requests can skip storage and quotas.</summary>
    internal void MarkComplete() => isComplete = true;

    /// <summary>Whether the operator has explicitly enabled interactive setup.</summary>
    internal bool IsEnabled => tokenDigest is not null;

    /// <summary>Optional forwarding configuration restricted to the operator's TLS proxy.</summary>
    internal ForwardedHeadersOptions? Forwarding { get; }

    /// <summary>Checks one fixed-length token with a constant-time digest comparison.</summary>
    internal bool IsAuthorized(HttpRequest request)
    {
        if (tokenDigest is null || !request.Headers.TryGetValue(TokenHeader, out var values) || values.Count != 1)
        {
            return false;
        }

        Span<byte> bytes = stackalloc byte[TokenBytes];
        Span<byte> digest = stackalloc byte[TokenBytes];
        try
        {
            return TryDecodeToken(values[0], bytes) && SHA256.TryHashData(bytes, digest, out _) &&
                CryptographicOperations.FixedTimeEquals(digest, tokenDigest);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
            CryptographicOperations.ZeroMemory(digest);
        }
    }

    /// <inheritdoc />
    public void Dispose()
    {
        AuthorizedAttempts.Dispose();
        ConcurrentAttempts.Dispose();
        FailedTokenAttempts.Dispose();
        if (tokenDigest is not null)
        {
            CryptographicOperations.ZeroMemory(tokenDigest);
        }
    }

    /// <summary>Uses one bucket for all peers, independent of any forwarded address.</summary>
    private static FixedWindowRateLimiter CreateRateLimiter() => new(new FixedWindowRateLimiterOptions
    {
        PermitLimit = 5,
        Window = TimeSpan.FromMinutes(1),
    });

    /// <summary>Decodes only the expected fixed-size deployment token.</summary>
    private static bool TryDecodeToken(string? value, Span<byte> bytes) => value?.Length == TokenBytes * 2 &&
        Convert.FromHexString(value, bytes, out _, out var written) == OperationStatus.Done && written == TokenBytes;
}
