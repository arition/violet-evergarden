using Violet.Infrastructure.Enrichment;
using Xunit;

namespace Violet.Tests;

/// <summary>Checks deployment policy and stable model-space identifiers without using a provider.</summary>
public sealed class DeepEnrichmentOptionsTests
{
    /// <summary>Credential rotation cannot change the index identity, but a model, endpoint, or dimension switch does.</summary>
    [Fact]
    public void EmbeddingIdentityUsesCanonicalEndpointAndDimensionButNotKey()
    {
        var original = CreateOptions("https://embedding.invalid/v1/", "alpha", "3", "synthetic-rotation-before");
        var rotated = CreateOptions("https://EMBEDDING.invalid:443/v1", "alpha", "3", "synthetic-rotation-after");
        Assert.NotNull(original.EmbeddingModelId);
        Assert.Equal(original.EmbeddingModelId, rotated.EmbeddingModelId);
        Assert.Equal(original.Signature, rotated.Signature);
        Assert.NotEqual(original.EmbeddingModelId, CreateOptions("https://other.invalid/v1", "alpha", "3").EmbeddingModelId);
        Assert.NotEqual(original.EmbeddingModelId, CreateOptions("https://embedding.invalid/v1", "beta", "3").EmbeddingModelId);
        Assert.NotEqual(original.EmbeddingModelId, CreateOptions("https://embedding.invalid/v1", "alpha", "4").EmbeddingModelId);
    }

    /// <summary>Both schemes accept optional credentials and keep the configured API prefix.</summary>
    [Theory]
    [InlineData("http://100.64.1.2:11434/v1", null, "http://100.64.1.2:11434/v1/")]
    [InlineData("http://MODEL:80", "synthetic-key", "http://model/")]
    [InlineData("http://example.org/api", "synthetic-key", "http://example.org/api/")]
    [InlineData("https://BÜCHER.example.:443/v1", null, "https://xn--bcher-kva.example/v1/")]
    [InlineData("https://example.org/", "synthetic-key", "https://example.org/")]
    public void CanonicalizesHttpAndHttpsEndpointsWithOptionalBearerKey(string baseUrl, string? apiKey, string canonicalBase)
    {
        var provider = CreateOptions(baseUrl, "alpha", "3", apiKey).Embeddings!;
        Assert.Equal(canonicalBase + "embeddings", provider.Endpoint.AbsoluteUri);
        Assert.Equal(apiKey, provider.ApiKey);
    }

    /// <summary>Leftover flags alone do not configure a provider or require a revision.</summary>
    [Fact]
    public void LegacyHttpFlagsAreIgnored()
    {
        var options = new DeepEnrichmentOptions(name => name switch
        {
            "Vision:AllowPrivateHttp" => "true",
            "Embeddings:AllowPrivateHttp" => "obsolete",
            _ => null,
        });
        Assert.False(options.IsEnabled);
    }

    /// <summary>Toggling search query embeddings leaves the index signature and model identity unchanged.</summary>
    [Fact]
    public void SendSearchQueriesDoesNotChangeIndexIdentity()
    {
        var disabled = CreateOptions("http://model/v1", "alpha", "3");
        var enabled = CreateOptions("http://model/v1", "alpha", "3", sendSearchQueries: true);
        Assert.False(disabled.SendSearchQueries);
        Assert.True(enabled.SendSearchQueries);
        Assert.Equal(disabled.Signature, enabled.Signature);
        Assert.Equal(disabled.EmbeddingModelId, enabled.EmbeddingModelId);
    }

    /// <summary>Invalid destinations and credentials cannot enable a provider.</summary>
    [Theory]
    [InlineData("https://synthetic-user@embedding.invalid/v1")]
    [InlineData("http://@synthetic.invalid/v1")]
    [InlineData("https://embedding.invalid/v1?synthetic-secret=value")]
    [InlineData("http://embedding.invalid/v1#synthetic")]
    [InlineData("ftp://synthetic.invalid/v1")]
    [InlineData("http://synthetic.invalid/v 1")]
    [InlineData("https://synthetic.invalid/v\u00011")]
    [InlineData("http://synthetic.invalid\\v1")]
    [InlineData("http://embedding.invalid/v1", "synthetic invalid")]
    public void UnsafeProviderSettingsAreRejectedWithoutEchoingValues(string baseUrl, string? apiKey = null)
    {
        var error = Assert.Throws<InvalidOperationException>(() => CreateOptions(baseUrl, "alpha", "3", apiKey));
        Assert.DoesNotContain("synthetic", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(baseUrl, error.Message, StringComparison.Ordinal);
    }

    /// <summary>Constructs settings using fixed synthetic values without reading operator environment variables.</summary>
    private static DeepEnrichmentOptions CreateOptions(string baseUrl, string model, string dimensions, string? apiKey = null,
        bool sendSearchQueries = false)
    {
        var configuration = new Dictionary<string, string?>
        {
            ["Revision"] = "5",
            ["Embeddings:BaseUrl"] = baseUrl,
            ["Embeddings:Model"] = model,
            ["Embeddings:Dimensions"] = dimensions,
            ["Embeddings:ApiKey"] = apiKey,
        };
        return new DeepEnrichmentOptions(configuration.GetValueOrDefault) { SendSearchQueries = sendSearchQueries };
    }
}
