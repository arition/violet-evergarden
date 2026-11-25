using System.Net;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace Violet.Tests;

/// <summary>
/// Exercises the API host over HTTP without external services.
/// </summary>
public sealed class ApiStartupTests
{
    /// <summary>
    /// Boots the API host and returns 404 for an unmapped route.
    /// </summary>
    [Fact]
    public async Task GetUnmappedRouteReturnsNotFound()
    {
        await using var application = new WebApplicationFactory<Program>();
        using var client = application.CreateClient();
        using var response = await client.GetAsync("/unmapped", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }
}
