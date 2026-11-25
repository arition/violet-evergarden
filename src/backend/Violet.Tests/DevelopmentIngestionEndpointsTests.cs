using System.Net;
using System.Net.Http.Json;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Violet.Tests;

/// <summary>Tests the temporary access boundary without opening a database connection.</summary>
public sealed class DevelopmentIngestionEndpointsTests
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
        foreach (var route in new[] { "preflight", "webpage", "image" })
        {
            using var response = await client.PostAsJsonAsync($"/api/ingest/{route}", new { }, cancellationToken);
            Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        }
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

        using var plainText = new StringContent("{}", Encoding.UTF8, "text/plain");
        using var nonJson = await client.PostAsync("/api/ingest/image", plainText, cancellationToken);
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, nonJson.StatusCode);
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
    [Fact]
    public async Task RejectsNonLoopbackPeerWithSpoofedForwardedAddress()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        await using var factory = CreateFactory("Development", isEnabled: true);
        var response = await factory.Server.SendAsync(context =>
        {
            context.Connection.RemoteIpAddress = IPAddress.Parse("192.0.2.7");
            context.Request.Method = "POST";
            context.Request.Path = "/api/ingest/preflight";
            context.Request.Host = new HostString("localhost");
            context.Request.Headers["X-Forwarded-For"] = "127.0.0.1";
        }, cancellationToken);
        Assert.Equal((int)HttpStatusCode.NotFound, response.Response.StatusCode);
    }

    /// <summary>Configures ingestion independently of the test runner's environment and connection defaults.</summary>
    internal static WebApplicationFactory<Program> CreateFactory(string environment, bool isEnabled, bool hasForwardedHeaders = false,
        string? blobRoot = null, string? connectionString = null) => new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
    {
        builder.UseEnvironment(environment);
        builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ForwardedHeaders_Enabled"] = hasForwardedHeaders.ToString(),
            ["Ingestion:EnableDevelopmentEndpoints"] = isEnabled.ToString(),
            ["Ingestion:BlobRoot"] = blobRoot,
            ["ConnectionStrings:Violet"] = connectionString,
        }));
    });
}
