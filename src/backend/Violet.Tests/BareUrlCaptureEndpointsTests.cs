using System.Net;
using System.Net.Http.Json;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Violet.Infrastructure.BlobStorage;
using Violet.Infrastructure.Ingestion;
using Violet.Infrastructure.UrlCapture;
using Xunit;

namespace Violet.Tests;

/// <summary>Exercises a URL-only Vault save against a disposable database and deterministic HTTP peers.</summary>
[Collection("Capture settings")]
public sealed class BareUrlCaptureEndpointsTests
{
    private const string Story = "This article describes how a small observatory measures the movement of distant stars, without the navigation or advertising from the original page.";

    /// <summary>Without a renderer, the redirected page's own styles and images are stored inline.</summary>
    [Fact]
    public async Task StandaloneCaptureStoresReaderAndInlinesResourcesFromEffectiveUrls()
    {
        using var origin = new UrlCaptureFixture(request => (request.RequestUri!.IdnHost, request.RequestUri.AbsolutePath) switch
        {
            ("example.test", _) => Redirect("https://publication.test/articles/story.html"),
            ("publication.test", "/articles/story.html") => Html($"""
                <title>Night sky field notes</title><link rel="stylesheet" href="../css/site.css">
                <link rel="prefetch" href="https://unexpected.test/unused"><base href="https://unexpected.test/">
                <body><nav>Navigation noise</nav><main><article><p>{Story}</p><p>{Story}</p>
                <img src="figure.png" alt="Star map"><img src="http://127.0.0.1/blocked"><script>untrusted_script()</script></article></main></body>
                """),
            ("publication.test", "/css/site.css") => Redirect("/theme/site.css"),
            ("publication.test", "/theme/site.css") => Content("@font-face { src: url('fonts/map.woff2'); } article { color: black; }", "text/css"),
            ("publication.test", "/theme/fonts/map.woff2") => Content("woff2-bytes", "font/woff2"),
            ("publication.test", "/articles/figure.png") => Content("image-bytes", "image/png"),
            _ => throw new InvalidOperationException($"Unexpected origin URL: {request.RequestUri}"),
        });
        await using var host = new CaptureTestHost(services => services.AddSingleton(new PublicHttpFetcher(origin)));
        var url = $"{host.BaseUrl}/shortlink";
        var result = await host.PostAsync<CaptureResult>("url", new { url = url + "#ignored" });
        var item = await host.ItemAsync(result.Id);
        Assert.Equal("Vault", result.Tier);
        Assert.Equal(url, item.CanonicalUrl);
        Assert.Equal("Night sky field notes", item.Title);
        Assert.Contains(Story, item.ReadableMarkdown);
        Assert.DoesNotContain("Navigation noise", item.ReadableMarkdown);
        Assert.Null(item.VisualSnapshotBlob);
        var archive = Encoding.UTF8.GetString(await host.ReadBlobAsync(Assert.IsType<string>(item.HtmlSnapshotBlob), BlobEncoding.ZstandardHtml));
        Assert.Contains("data:image/png;base64,aW1hZ2UtYnl0ZXM=", archive);
        Assert.Contains("data:font/woff2;base64,d29mZjItYnl0ZXM=", archive);
        Assert.DoesNotContain("127.0.0.1", archive);
        Assert.DoesNotContain("unexpected.test", archive);
        Assert.DoesNotContain("untrusted_script", archive);
    }

    /// <summary>The renderer's dynamic HTML and screenshot are passed through the normal archive and blob gates.</summary>
    [Fact]
    public async Task RendererSnapshotStoresDynamicHtmlAndVisualAndCanReuseTheScreenshot()
    {
        UrlCaptureFixture? renderer = null;
        using var origin = new UrlCaptureFixture(_ => Html($"<title>Fallback</title><article>{Story}</article>"));
        await using var host = new CaptureTestHost(services =>
        {
            services.AddSingleton(new PublicHttpFetcher(origin));
            services.AddSingleton(_ => new RendererClient("http://renderer:3000", renderer!));
        });
        await host.SetSettingAsync("visual_snapshots_enabled", true);
        var png = await host.MakePngAsync();
        var available = true;
        var wantsVisual = new List<bool>();
        renderer = new UrlCaptureFixture(request =>
        {
            Assert.Equal("http://renderer:3000/snapshot", request.RequestUri!.AbsoluteUri);
            var input = request.Content!.ReadFromJsonAsync<RendererRequest>(host.Token).GetAwaiter().GetResult();
            Assert.StartsWith(host.BaseUrl, input!.Url);
            wantsVisual.Add(input.Visual);
            return available ? RendererReply(visual: input.Visual ? png.Bytes : null) : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        });

        var url = $"{host.BaseUrl}/rendered";
        var first = await host.PostAsync<CaptureResult>("url", new { url });
        var item = await host.ItemAsync(first.Id);
        Assert.Equal("Rendered fixture", item.Title);
        Assert.Contains(Story, item.ReadableMarkdown);
        Assert.Contains("Dynamically created", Encoding.UTF8.GetString(await host.ReadBlobAsync(item.HtmlSnapshotBlob!, BlobEncoding.ZstandardHtml)));
        Assert.Equal(png.Bytes, await host.ReadBlobAsync(item.VisualSnapshotBlob!));

        available = false;
        var second = await host.PostAsync<CaptureResult>("url", new { url });
        Assert.Equal(first.Id, second.Id);
        item = await host.ItemAsync(second.Id);
        Assert.Equal("Fallback", item.Title);
        Assert.Equal(png.Sha256, item.VisualSnapshotBlob);
        Assert.Equal([true, false], wantsVisual);
    }

    /// <summary>Enabling visual output does not allow an unavailable renderer to silently drop a required snapshot.</summary>
    [Fact]
    public async Task MissingRequiredRendererDoesNotCreatePartialVaultItem()
    {
        using var origin = new UrlCaptureFixture(_ => throw new InvalidOperationException("No fallback should be fetched."));
        await using var host = new CaptureTestHost(services => services.AddSingleton(new PublicHttpFetcher(origin)));
        await host.SetSettingAsync("visual_snapshots_enabled", true);
        await host.ExpectAsync("url", new { url = host.BaseUrl }, HttpStatusCode.ServiceUnavailable);
        Assert.False(await host.Db.Items.AnyAsync(item => item.CanonicalUrl!.StartsWith(host.BaseUrl), host.Token));
        Assert.Empty(host.Files());
    }

    /// <summary>A later recapture fulfills the original promotion requirements even if the setting changed.</summary>
    [Fact]
    public async Task RecaptureFulfillsDurablePromotionRequestOnlyAfterBothSnapshotsAreAvailable()
    {
        UrlCaptureFixture? renderer = null;
        await using var host = new CaptureTestHost(services => services.AddSingleton(_ => new RendererClient("http://renderer:3000", renderer!)));
        var png = await host.MakePngAsync();
        var available = false;
        renderer = new UrlCaptureFixture(request =>
        {
            var input = request.Content!.ReadFromJsonAsync<RendererRequest>(host.Token).GetAwaiter().GetResult();
            Assert.True(input!.Visual);
            return available ? RendererReply(png.Bytes) : new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        });
        var url = $"{host.BaseUrl}/promoted";
        var stream = await host.PostAsync<CaptureResult>("webpage", new { tier = "Stream", url });
        await host.SetSettingAsync("visual_snapshots_enabled", true);
        await host.VerifyAsync(HttpMethod.Put, $"/api/items/{stream.Id}/promote", HttpStatusCode.NoContent);
        await host.SetSettingAsync("visual_snapshots_enabled", false);
        await host.ExpectAsync("url", new { url }, HttpStatusCode.ServiceUnavailable);
        Assert.Null((await host.ItemAsync(stream.Id)).HtmlSnapshotBlob);
        Assert.True(await host.Db.VaultSnapshotRequests.AnyAsync(request => request.ItemId == stream.Id && request.RequestVisual, host.Token));

        available = true;
        var recapture = await host.PostAsync<CaptureResult>("url", new { url });
        Assert.Equal(stream.Id, recapture.Id);
        var archived = await host.ItemAsync(recapture.Id);
        Assert.NotNull(archived.HtmlSnapshotBlob);
        Assert.Equal(png.Sha256, archived.VisualSnapshotBlob);
        Assert.False(await host.Db.VaultSnapshotRequests.AnyAsync(request => request.ItemId == stream.Id, host.Token));
    }

    /// <summary>A renderer policy rejection stays visible even for a save that does not need a screenshot.</summary>
    [Fact]
    public async Task RendererPolicyRejectionDoesNotInvokeFallback()
    {
        using var renderer = new UrlCaptureFixture(_ => new HttpResponseMessage(HttpStatusCode.UnprocessableEntity));
        using var origin = new UrlCaptureFixture(_ => throw new InvalidOperationException("Rejected URLs must not be retried."));
        await using var host = new CaptureTestHost(services =>
        {
            services.AddSingleton(new PublicHttpFetcher(origin));
            services.AddSingleton(new RendererClient("http://renderer:3000", renderer));
        });
        await host.ExpectAsync("url", new { url = host.BaseUrl }, HttpStatusCode.BadRequest);
        Assert.False(await host.Db.Items.AnyAsync(item => item.CanonicalUrl!.StartsWith(host.BaseUrl), host.Token));
    }

    /// <summary>Builds an ordinary HTTP redirect response.</summary>
    private static HttpResponseMessage Redirect(string target) => new(HttpStatusCode.Found) { Headers = { Location = new Uri(target, UriKind.RelativeOrAbsolute) } };

    /// <summary>Builds a fixture HTML response.</summary>
    private static HttpResponseMessage Html(string html) => Content(html, "text/html");

    /// <summary>Returns fixture bytes under their expected media type.</summary>
    private static HttpResponseMessage Content(string text, string type) => new(HttpStatusCode.OK) { Content = new StringContent(text, Encoding.UTF8, type) };

    /// <summary>Returns the renderer's private JSON response, with a rendered DOM and a Base64 PNG if requested.</summary>
    private static HttpResponseMessage RendererReply(byte[]? visual) => new(HttpStatusCode.OK)
    {
        Content = JsonContent.Create(new
        {
            effectiveUrl = "https://publication.test/articles/rendered.html",
            html = $"<!doctype html><html><head><title>Rendered fixture</title></head><body><article><p>{Story}</p><p>Dynamically created.</p></article></body></html>",
            visualSnapshot = visual,
        }),
    };

    /// <summary>Fields expected by the scripted renderer.</summary>
    private sealed record RendererRequest(string Url, bool Visual);
}

/// <summary>Serves deterministic responses without resolving or reaching external hosts.</summary>
internal sealed class UrlCaptureFixture(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
{
    /// <inheritdoc />
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(respond(request));
    }
}
