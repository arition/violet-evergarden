using System.Net;
using System.Net.Http.Json;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Violet.Tests;

/// <summary>Tests the local Development capture and curation boundary without opening a database connection.</summary>
public sealed class LocalDevelopmentEndpointsTests
{
    /// <summary>Capture routes are unavailable unless explicitly enabled in Development without forwarded headers.</summary>
    [Theory]
    [InlineData("Development", false, false)]
    [InlineData("Production", true, false)]
    [InlineData("Development", true, true)]
    public async Task UnavailableOutsideDirectOptInDevelopment(string environment, bool isEnabled, bool hasForwardedHeaders)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var factory = CreateFactory(environment, isEnabled, hasForwardedHeaders);
        factory.UseKestrel(0);
        using var client = factory.CreateClient();
        foreach (var route in new[] { "/api/ingest/preflight", "/api/ingest/webpage", "/api/ingest/image", "/api/ingest/url",
            $"/api/items/{Guid.NewGuid()}/tags/manual" })
        {
            using var response = await client.PostAsJsonAsync(route, new { }, cancellationToken);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
        using var promote = await client.PutAsync($"/api/items/{Guid.NewGuid()}/promote", null, cancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, promote.StatusCode);
    }

    /// <summary>A local socket alone is insufficient, and non-JSON browser forms cannot invoke the routes.</summary>
    [Fact]
    public async Task RequiresLoopbackHostAndJson()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var directory = new TestBlobDirectory();
        await using var factory = CreateFactory("Development", isEnabled: true, blobRoot: directory.Path);
        factory.UseKestrel(0);
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/ingest/preflight") { Content = JsonContent.Create(new { }) };
        request.Headers.Host = "not-local.example";
        request.Headers.Add("X-Forwarded-Host", "localhost");
        using var nonLocalHost = await client.SendAsync(request, cancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, nonLocalHost.StatusCode);

        using var curation = new HttpRequestMessage(HttpMethod.Put, $"/api/items/{Guid.NewGuid()}/promote");
        curation.Headers.Host = "not-local.example";
        using var nonLocalCuration = await client.SendAsync(curation, cancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, nonLocalCuration.StatusCode);

        using var plainText = new StringContent("{}", Encoding.UTF8, "text/plain");
        using var nonJson = await client.PostAsync("/api/ingest/image", plainText, cancellationToken);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, nonJson.StatusCode);
        using var form = new FormUrlEncodedContent(new Dictionary<string, string> { ["name"] = "harbor" });
        using var nonJsonTag = await client.PostAsync($"/api/items/{Guid.NewGuid()}/tags/manual", form, cancellationToken);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, nonJsonTag.StatusCode);
    }

    /// <summary>Present credentials or forwarding headers cannot fall through to ownerless loopback capture.</summary>
    [Theory]
    [InlineData("Authorization", "Basic invalid")]
    [InlineData("Authorization", "Bearer invalid")]
    [InlineData("Forwarded", "proto=https")]
    [InlineData("X-Forwarded-For", "198.51.100.1")]
    [InlineData("X-Forwarded-Host", "violet.test")]
    [InlineData("X-Forwarded-Proto", "https")]
    public async Task RejectsCredentialsAndForwardingOnDirectLoopbackBypass(string header, string value)
    {
        await using var factory = CreateFactory("Development", isEnabled: true);
        factory.UseKestrel(0);
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/ingest/preflight") { Content = JsonContent.Create(new { }) };
        request.Headers.Add(header, value);
        using var response = await client.SendAsync(request, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    /// <summary>Rejects oversized JSON on the small preflight route before opening storage.</summary>
    [Fact]
    public async Task LimitsPreflightRequestSize()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var directory = new TestBlobDirectory();
        await using var factory = CreateFactory("Development", isEnabled: true, blobRoot: directory.Path);
        factory.UseKestrel(0);
        using var client = factory.CreateClient();
        using var oversized = new StringContent(new string(' ', 128 * 1024) + "{}", Encoding.UTF8, "application/json");
        using var response = await client.PostAsync("/api/ingest/preflight", oversized, cancellationToken);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
    }

    /// <summary>Forwarded headers cannot turn a remote TCP peer into a local caller.</summary>
    [Theory]
    [InlineData("POST", "/api/ingest/preflight")]
    [InlineData("POST", "/api/ingest/url")]
    [InlineData("GET", "/api/items/11111111-1111-1111-1111-111111111111/curation")]
    [InlineData("PUT", "/api/items/11111111-1111-1111-1111-111111111111/promote")]
    public async Task RejectsNonLoopbackPeerWithSpoofedForwardedAddress(string method, string path)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var factory = CreateFactory("Development", isEnabled: true);
        var response = await factory.Server.SendAsync(context =>
        {
            context.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.7");
            context.Request.Method = method;
            context.Request.Path = path;
            context.Request.Host = new HostString("localhost");
            context.Request.Headers["X-Forwarded-For"] = "127.0.0.1";
        }, cancellationToken);
        Assert.Equal((int)HttpStatusCode.NotFound, response.Response.StatusCode);
    }

    /// <summary>Configures ingestion independently of the test runner's environment and connection defaults.</summary>
    internal static WebApplicationFactory<Program> CreateFactory(string environment, bool isEnabled, bool hasForwardedHeaders = false,
        string? blobRoot = null, string? connectionString = null, bool isRetentionEnabled = false) => new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
    {
        builder.UseEnvironment(environment);
        builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ForwardedHeaders_Enabled"] = hasForwardedHeaders.ToString(),
            ["Ingestion:EnableDevelopmentEndpoints"] = isEnabled.ToString(),
            ["Ingestion:BlobRoot"] = blobRoot,
            ["ConnectionStrings:Violet"] = connectionString,
            ["Retention:Enabled"] = isRetentionEnabled.ToString(),
        }));
    });
}
