using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using Violet.Infrastructure.Ingestion;

namespace Violet.Infrastructure.UrlCapture;

/// <summary>Fetches public HTTP(S) resources without ambient network settings or credentials.</summary>
internal sealed class PublicHttpFetcher : IDisposable
{
    internal const int MaxDocumentBytes = 1024 * 1024;
    private const int MaxRedirects = 4;
    private static readonly string[] LocalDomainSuffixes = [".localhost", ".local", ".internal", ".home.arpa", ".onion"];
    private static readonly IPNetwork Ipv6GlobalUnicast = IPNetwork.Parse("2000::/3");
    private static readonly IPNetwork[] SpecialUseNetworks =
    [
        IPNetwork.Parse("0.0.0.0/8"),
        IPNetwork.Parse("10.0.0.0/8"),
        IPNetwork.Parse("100.64.0.0/10"),
        IPNetwork.Parse("127.0.0.0/8"),
        IPNetwork.Parse("169.254.0.0/16"),
        IPNetwork.Parse("172.16.0.0/12"),
        IPNetwork.Parse("192.0.0.0/24"),
        IPNetwork.Parse("192.0.2.0/24"),
        IPNetwork.Parse("192.31.196.0/24"),
        IPNetwork.Parse("192.52.193.0/24"),
        IPNetwork.Parse("192.88.99.0/24"),
        IPNetwork.Parse("192.168.0.0/16"),
        IPNetwork.Parse("192.175.48.0/24"),
        IPNetwork.Parse("198.18.0.0/15"),
        IPNetwork.Parse("198.51.100.0/24"),
        IPNetwork.Parse("203.0.113.0/24"),
        IPNetwork.Parse("224.0.0.0/3"),
        IPNetwork.Parse("2001::/23"),
        IPNetwork.Parse("2001:db8::/32"),
        IPNetwork.Parse("2002::/16"),
        IPNetwork.Parse("2620:4f:8000::/48"),
        IPNetwork.Parse("3fff::/20"),
    ];
    private readonly HttpClient client;

    /// <summary>Rejects a connection before passing any addresses to the dialer.</summary>
    internal PublicHttpFetcher(Func<string, CancellationToken, Task<IPAddress[]>> resolve,
        Func<IPEndPoint, CancellationToken, ValueTask<Stream>> connect)
        : this(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
            MaxResponseHeadersLength = 32,
            MaxResponseDrainSize = 0,
            PooledConnectionLifetime = TimeSpan.Zero,
            ConnectTimeout = TimeSpan.FromSeconds(3),
            SslOptions = new SslClientAuthenticationOptions
            {
                // An untrusted certificate must not trigger a separate, unpinned AIA download.
                CertificateChainPolicy = new X509ChainPolicy { DisableCertificateDownloads = true },
            },
            ConnectCallback = async (context, token) =>
            {
                var host = context.DnsEndPoint.Host.Trim('[', ']', '.');
                var addresses = IPAddress.TryParse(host, out var literal) ? [literal] : await resolve(host, token);
                if (addresses.Any(address => !IsPublicAddress(address)))
                {
                    throw new UrlCaptureException(UrlCaptureFailure.Rejected, "The URL resolves to a non-public address.");
                }
                foreach (var address in addresses.Take(8))
                {
                    try
                    {
                        // The approved IP is the socket destination; the original host is still used for HTTP and TLS.
                        return await connect(new IPEndPoint(address, context.DnsEndPoint.Port), token);
                    }
                    catch (SocketException) when (!token.IsCancellationRequested)
                    {
                        // An origin can publish both IPv4 and IPv6 even when only one is reachable here.
                    }
                }
                throw new SocketException((int)SocketError.HostUnreachable);
            },
        })
    {
    }

    /// <summary>Owns the HTTP transport, including its lifetime in the service container.</summary>
    internal PublicHttpFetcher(HttpMessageHandler transport) => client = new HttpClient(transport) { Timeout = Timeout.InfiniteTimeSpan };

    /// <summary>Uses the machine resolver for fully qualified names and opens TCP sockets to vetted addresses only.</summary>
    internal static PublicHttpFetcher Create() => new((host, token) => Dns.GetHostAddressesAsync(host + ".", token), ConnectAsync);

    /// <summary>Checks URL syntax and literal addresses before any outbound request is made.</summary>
    internal static Uri RequirePublicUrl(string? value)
    {
        var authorityStart = value?.IndexOf("://", StringComparison.Ordinal) ?? -1;
        if (authorityStart <= 0 || value!.Contains('\\'))
        {
            throw RejectUrl();
        }
        var afterScheme = value.AsSpan(authorityStart + 3);
        var authorityEnd = afterScheme.IndexOfAny('/', '?', '#');
        var authority = authorityEnd < 0 ? afterScheme : afterScheme[..authorityEnd];
        if (authority.IsEmpty || authority.ContainsAny('%', '@'))
        {
            throw RejectUrl();
        }
        Uri url;
        try
        {
            url = new Uri(CaptureInput.CanonicalizeUrl(value, "url")!);
        }
        catch (Exception exception) when (exception is CaptureRejectedException or UriFormatException)
        {
            throw RejectUrl();
        }
        var host = url.IdnHost.TrimEnd('.');
        if (!url.IsDefaultPort || host.Length == 0 ||
            (IPAddress.TryParse(host.Trim('[', ']'), out var literal) ? !IsPublicAddress(literal) :
                url.HostNameType != UriHostNameType.Dns || !host.Contains('.') ||
                LocalDomainSuffixes.Any(suffix => host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))))
        {
            throw new UrlCaptureException(UrlCaptureFailure.Rejected, "Only public HTTP(S) destinations on their default ports are allowed.");
        }
        return url;
    }

    /// <summary>Checks the whole redirect chain and reads no more than the caller's byte allowance.</summary>
    internal async Task<FetchedResource> GetAsync(Uri url, int byteLimit, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            for (var redirects = 0; ; redirects++)
            {
                url = RequirePublicUrl(url.AbsoluteUri);
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.UserAgent.ParseAdd("VioletCapture/1.0");
                request.Headers.AcceptEncoding.ParseAdd("identity");
                request.Headers.ConnectionClose = true;
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
                if (IsRedirect(response.StatusCode))
                {
                    if (redirects == MaxRedirects || response.Headers.Location is not { } location ||
                        !Uri.TryCreate(url, location, out var next))
                    {
                        throw new UrlCaptureException(UrlCaptureFailure.Upstream, "The origin returned an invalid or excessive redirect chain.");
                    }
                    url = next;
                    continue;
                }
                if (!response.IsSuccessStatusCode || response.Content.Headers.ContentEncoding.Any(value =>
                    !value.Equals("identity", StringComparison.OrdinalIgnoreCase)))
                {
                    throw new UrlCaptureException(UrlCaptureFailure.Upstream, "The origin did not return a supported response.");
                }
                return new FetchedResource(url, response.Content.Headers.ContentType,
                    await ReadBoundedAsync(response.Content, byteLimit, deadline.Token));
            }
        }
        catch (HttpRequestException exception) when (exception.InnerException is UrlCaptureException policyError)
        {
            throw policyError;
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException ||
            exception is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new UrlCaptureException(UrlCaptureFailure.Upstream, "The origin could not be fetched.");
        }
    }

    /// <summary>Bounds actual bytes read even if a peer omits or understates its Content-Length.</summary>
    internal static async Task<byte[]> ReadBoundedAsync(HttpContent content, int limit, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength > limit)
        {
            throw new UrlCaptureException(UrlCaptureFailure.Upstream, "The response exceeded the capture size limit.");
        }
        await using var source = await content.ReadAsStreamAsync(cancellationToken);
        using var bytes = new MemoryStream();
        var buffer = new byte[16 * 1024];
        int read;
        while ((read = await source.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, limit - bytes.Length + 1)), cancellationToken)) != 0)
        {
            if (bytes.Length + read > limit)
            {
                throw new UrlCaptureException(UrlCaptureFailure.Upstream, "The response exceeded the capture size limit.");
            }
            bytes.Write(buffer, 0, read);
        }
        return bytes.ToArray();
    }

    /// <summary>Allows global unicast destinations, excluding IANA special-use and IPv6 transition ranges.</summary>
    internal static bool IsPublicAddress(IPAddress address) =>
        (address.AddressFamily == AddressFamily.InterNetwork ||
            address.AddressFamily == AddressFamily.InterNetworkV6 && address.ScopeId == 0 && Ipv6GlobalUnicast.Contains(address)) &&
        !SpecialUseNetworks.Any(network => network.Contains(address));

    /// <summary>Keeps malformed URL details out of error responses.</summary>
    private static UrlCaptureException RejectUrl() =>
        new(UrlCaptureFailure.Rejected, "A public HTTP(S) URL without credentials is required.");

    /// <summary>Excludes response types that do not instruct a GET client to navigate.</summary>
    private static bool IsRedirect(HttpStatusCode status) => (int)status is 301 or 302 or 303 or 307 or 308;

    /// <summary>Dials the numeric endpoint without a second name lookup.</summary>
    private static async ValueTask<Stream> ConnectAsync(IPEndPoint endpoint, CancellationToken cancellationToken)
    {
        var socket = new Socket(endpoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            await socket.ConnectAsync(endpoint, cancellationToken);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    /// <inheritdoc />
    public void Dispose() => client.Dispose();
}

/// <summary>Bytes and media type from the effective, validated URL.</summary>
internal sealed record FetchedResource(Uri Url, MediaTypeHeaderValue? ContentType, byte[] Bytes);
