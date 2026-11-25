using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;

namespace Violet.Infrastructure.UrlCapture;

/// <summary>Calls the optional operator-configured renderer. Its endpoint never comes from capture input.</summary>
internal sealed class RendererClient : IDisposable
{
    private const int MaxScreenshotBytes = 8 * 1024 * 1024;
    private const int MaxReplyBytes = 16 * 1024 * 1024;
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly HttpClient client;
    private readonly Uri? endpoint;

    /// <summary>Builds a separate client that cannot follow a sidecar redirect or send ambient credentials.</summary>
    internal RendererClient(string? baseUrl) : this(baseUrl, new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
        MaxResponseHeadersLength = 16,
        MaxResponseDrainSize = 0,
        ConnectTimeout = TimeSpan.FromSeconds(2),
        SslOptions = new SslClientAuthenticationOptions
        {
            CertificateChainPolicy = new X509ChainPolicy { DisableCertificateDownloads = true },
        },
    })
    {
    }

    /// <summary>Validates the trusted renderer configuration independently of public-origin rules.</summary>
    internal RendererClient(string? baseUrl, HttpMessageHandler transport)
    {
        if (!string.IsNullOrWhiteSpace(baseUrl))
        {
            if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https") ||
                uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0 || uri.AbsolutePath != "/")
            {
                throw new InvalidOperationException("Renderer:BaseUrl must be an HTTP(S) base URL without credentials, path, query, or fragment.");
            }
            endpoint = new Uri(uri, "snapshot");
        }
        client = new HttpClient(transport) { Timeout = Timeout.InfiniteTimeSpan };
    }

    /// <summary>Returns validated output, or null if the optional renderer is absent or unavailable.</summary>
    internal async Task<RenderedPage?> TryRenderAsync(Uri url, bool isVisualRequested, CancellationToken cancellationToken)
    {
        if (endpoint is null)
        {
            return null;
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(18));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = JsonContent.Create(new RenderRequest(url.AbsoluteUri, isVisualRequested)),
            };
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if (response.StatusCode == HttpStatusCode.UnprocessableEntity)
            {
                throw new UrlCaptureException(UrlCaptureFailure.Rejected, "The renderer rejected the public URL or a navigation redirect.");
            }
            if (response.StatusCode != HttpStatusCode.OK || response.Content.Headers.ContentType?.MediaType != "application/json")
            {
                return null;
            }
            var bytes = await PublicHttpFetcher.ReadBoundedAsync(response.Content, MaxReplyBytes, deadline.Token);
            var reply = JsonSerializer.Deserialize<RenderReply>(bytes, JsonOptions);
            if (reply?.Html is not { Length: > 0 } html || Encoding.UTF8.GetByteCount(html) > PublicHttpFetcher.MaxDocumentBytes ||
                isVisualRequested && reply.VisualSnapshot is not { Length: > 0 and <= MaxScreenshotBytes } || !isVisualRequested && reply.VisualSnapshot is not null)
            {
                return null;
            }
            var effectiveUrl = PublicHttpFetcher.RequirePublicUrl(reply.EffectiveUrl);
            return new RenderedPage(new FetchedResource(effectiveUrl, new MediaTypeHeaderValue("text/html") { CharSet = "utf-8" },
                Encoding.UTF8.GetBytes(html)), reply.VisualSnapshot);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or JsonException ||
            exception is UrlCaptureException { Failure: UrlCaptureFailure.Upstream } ||
            exception is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>Tells the renderer whether the Vault save needs a screenshot.</summary>
    private sealed record RenderRequest(string Url, bool Visual);

    /// <summary>Untrusted page content returned by the renderer, with the PNG encoded as Base64 in JSON.</summary>
    private sealed record RenderReply(string? EffectiveUrl, string? Html, byte[]? VisualSnapshot);

    /// <inheritdoc />
    public void Dispose() => client.Dispose();
}

/// <summary>The rendered DOM bytes and optional PNG from an isolated browser context.</summary>
internal sealed record RenderedPage(FetchedResource Document, byte[]? VisualSnapshot);
