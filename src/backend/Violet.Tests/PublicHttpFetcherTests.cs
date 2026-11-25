using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Violet.Infrastructure.UrlCapture;
using Xunit;

namespace Violet.Tests;

/// <summary>Tests the public fetch boundary without contacting any third-party destination.</summary>
public sealed class PublicHttpFetcherTests
{
    /// <summary>Rejects non-HTTP schemes, credentials, local names, non-web ports, and special-use IPs before dialing.</summary>
    [Theory]
    [InlineData("file:///index.html")]
    [InlineData("https://name:secret@archive.test/")]
    [InlineData("https://preview.localhost/")]
    [InlineData("http://singlelabel/")]
    [InlineData("https://archive.test:3000/")]
    [InlineData("http://127.0.0.1/")]
    [InlineData("http://100.64.0.1/")]
    [InlineData("http://192.0.2.1/")]
    [InlineData("http://192.31.196.1/")]
    [InlineData("http://192.52.193.1/")]
    [InlineData("http://192.175.48.1/")]
    [InlineData("http://169.254.0.1/")]
    [InlineData("http://[::ffff:127.0.0.1]/")]
    [InlineData("http://[64:ff9b::127.0.0.1]/")]
    [InlineData("http://[fe80::1]/")]
    [InlineData("http://[2001:db8::1]/")]
    [InlineData("http://[2620:4f:8000::1]/")]
    public void InvalidDestinationsAreRejected(string value) =>
        Assert.Equal(UrlCaptureFailure.Rejected, Assert.Throws<UrlCaptureException>(() => PublicHttpFetcher.RequirePublicUrl(value)).Failure);

    /// <summary>A mixed public/private DNS response is rejected in its entirety before any connection.</summary>
    [Fact]
    public async Task DnsWithPrivateAnswerDoesNotDialAnyAddress()
    {
        using var fetcher = new PublicHttpFetcher((_, _) => Task.FromResult<IPAddress[]>([IPAddress.Parse("93.184.216.34"), IPAddress.Loopback]),
            (_, _) => throw new InvalidOperationException("An unapproved address set cannot reach the dialer."));
        var exception = await Assert.ThrowsAsync<UrlCaptureException>(() => fetcher.GetAsync(new Uri("http://origin.test/"), 1024,
            TestContext.Current.CancellationToken));
        Assert.Equal(UrlCaptureFailure.Rejected, exception.Failure);
    }

    /// <summary>A new redirect gets a new address check, and the checked endpoint is the one passed to the socket.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RedirectRevalidatesDnsAndNeverResendsOriginCookies(bool addressChanged)
    {
        var token = TestContext.Current.CancellationToken;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var observed = new ConcurrentQueue<IPEndPoint>();
        var lookups = 0;
        var approved = IPAddress.Parse("93.184.216.34");
        using var fetcher = new PublicHttpFetcher((host, _) =>
        {
            Assert.Equal("origin.test", host);
            return Task.FromResult<IPAddress[]>([Interlocked.Increment(ref lookups) == 1 || !addressChanged ? approved : IPAddress.Loopback]);
        }, async (destination, cancellationToken) =>
        {
            observed.Enqueue(destination);
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            await socket.ConnectAsync(listener.LocalEndpoint, cancellationToken);
            return new NetworkStream(socket, ownsSocket: true);
        });
        var first = ReplyAsync(listener, "HTTP/1.1 302 Found\r\nLocation: /next\r\nSet-Cookie: should_not_be_sent=1\r\nContent-Length: 0\r\nConnection: close\r\n\r\n", token);
        var capture = fetcher.GetAsync(new Uri("http://origin.test/start"), 1024, token);
        Assert.Contains("Host: origin.test", await first, StringComparison.OrdinalIgnoreCase);
        if (addressChanged)
        {
            var exception = await Assert.ThrowsAsync<UrlCaptureException>(() => capture);
            Assert.Equal(UrlCaptureFailure.Rejected, exception.Failure);
            Assert.Single(observed);
        }
        else
        {
            var second = await ReplyAsync(listener, "HTTP/1.1 200 OK\r\nContent-Type: text/html\r\nContent-Length: 3\r\nConnection: close\r\n\r\nnew", token);
            Assert.DoesNotContain("cookie:", second, StringComparison.OrdinalIgnoreCase);
            Assert.Equal("new", Encoding.UTF8.GetString((await capture).Bytes));
            Assert.Equal(2, observed.Count);
        }
        Assert.Equal(2, lookups);
        Assert.All(observed, endpoint => Assert.Equal(new IPEndPoint(approved, 80), endpoint));
    }

    /// <summary>Rejects a response that exceeds the limit even when the remote server sends no length.</summary>
    [Fact]
    public async Task LimitsStreamedResponseWithoutLength()
    {
        using var fetcher = new PublicHttpFetcher(new UrlCaptureFixture(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StreamContent(new LengthlessStream(new byte[65])),
        }));
        var exception = await Assert.ThrowsAsync<UrlCaptureException>(() => fetcher.GetAsync(new Uri("https://origin.test/"), 64,
            TestContext.Current.CancellationToken));
        Assert.Equal(UrlCaptureFailure.Upstream, exception.Failure);
    }

    /// <summary>Observes a request on the disposable listener used by the test dialer.</summary>
    private static async Task<string> ReplyAsync(TcpListener listener, string reply, CancellationToken cancellationToken)
    {
        using var client = await listener.AcceptTcpClientAsync(cancellationToken);
        await using var stream = client.GetStream();
        using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
        var headers = new StringBuilder();
        while (await reader.ReadLineAsync(cancellationToken) is { Length: > 0 } line)
        {
            headers.AppendLine(line);
        }
        await stream.WriteAsync(Encoding.ASCII.GetBytes(reply), cancellationToken);
        return headers.ToString();
    }

    /// <summary>Represents a network stream without a seekable length.</summary>
    private sealed class LengthlessStream(byte[] contents) : MemoryStream(contents)
    {
        /// <inheritdoc />
        public override bool CanSeek => false;
    }
}
