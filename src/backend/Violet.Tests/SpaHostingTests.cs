using System.Net;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace Violet.Tests;

/// <summary>Serves a built web app from the API origin while API paths keep their own responses.</summary>
public sealed class SpaHostingTests : IDisposable
{
    private const string Shell = "<!doctype html><title>Violet</title><div id=\"app\"></div>";
    private const string Script = "console.log('violet')";
    private readonly DirectoryInfo webRoot = Directory.CreateTempSubdirectory("violet-web-");

    /// <summary>Writes a minimal built app with one fingerprinted asset.</summary>
    public SpaHostingTests()
    {
        File.WriteAllText(Path.Combine(webRoot.FullName, "index.html"), Shell);
        Directory.CreateDirectory(Path.Combine(webRoot.FullName, "assets"));
        File.WriteAllText(Path.Combine(webRoot.FullName, "assets", "index-3f9a.js"), Script);
    }

    /// <summary>Client routes load the app shell and revalidate it on each load.</summary>
    [Theory]
    [InlineData("/")]
    [InlineData("/items/7d0bb7c4-08cb-4d23-9a1f-0b0f7a3f5f6e")]
    [InlineData("/pair")]
    [InlineData("/settings")]
    public async Task ClientRoutesServeTheAppShell(string path)
    {
        await using var app = CreateApp();
        using var client = app.CreateClient();
        using var response = await client.GetAsync(path, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
        Assert.True(response.Headers.CacheControl?.NoCache);
        Assert.Equal(Shell, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    /// <summary>Fingerprinted assets are cached for a year; missing files are not answered with the shell.</summary>
    [Fact]
    public async Task AssetsAreServedAsImmutableFiles()
    {
        await using var app = CreateApp();
        using var client = app.CreateClient();
        var token = TestContext.Current.CancellationToken;
        using var asset = await client.GetAsync("/assets/index-3f9a.js", token);
        using var missingFile = await client.GetAsync("/assets/missing-0000.js", token);
        using var assetDirectory = await client.GetAsync("/assets", token);

        Assert.Equal(HttpStatusCode.OK, asset.StatusCode);
        Assert.Equal(Script, await asset.Content.ReadAsStringAsync(token));
        Assert.Equal(TimeSpan.FromDays(365), asset.Headers.CacheControl?.MaxAge);
        Assert.Contains(asset.Headers.CacheControl!.Extensions, extension => extension.Name == "immutable");
        Assert.Equal(HttpStatusCode.NotFound, missingFile.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, assetDirectory.StatusCode);
    }

    /// <summary>The public liveness probe returns a health response, not the app shell.</summary>
    [Fact]
    public async Task HealthEndpointReportsLiveness()
    {
        await using var app = CreateApp();
        using var client = app.CreateClient();
        var token = TestContext.Current.CancellationToken;
        using var response = await client.GetAsync("/api/health", token);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("text/plain", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("Healthy", await response.Content.ReadAsStringAsync(token));
    }

    /// <summary>Unknown API paths stay 404 and known routes keep 405 for the wrong method, in any letter case.</summary>
    [Theory]
    [InlineData("/api", HttpStatusCode.NotFound)]
    [InlineData("/api/unknown", HttpStatusCode.NotFound)]
    [InlineData("/API/Unknown/route", HttpStatusCode.NotFound)]
    [InlineData("/api/auth/setup", HttpStatusCode.MethodNotAllowed)]
    public async Task ApiPathsNeverFallBackToTheShell(string path, HttpStatusCode expected)
    {
        await using var app = CreateApp();
        using var client = app.CreateClient();
        using var response = await client.GetAsync(path, TestContext.Current.CancellationToken);

        Assert.Equal(expected, response.StatusCode);
        Assert.NotEqual(Shell, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    /// <inheritdoc />
    public void Dispose() => webRoot.Delete(recursive: true);

    /// <summary>Hosts the API with the temporary build as its web root.</summary>
    private WebApplicationFactory<Program> CreateApp() =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(builder => builder.UseWebRoot(webRoot.FullName));
}
