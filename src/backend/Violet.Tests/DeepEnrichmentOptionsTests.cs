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
        var original = Options("https://embedding.invalid/v1/", "alpha", "3", "synthetic-rotation-before");
        var rotated = Options("https://EMBEDDING.invalid:443/v1", "alpha", "3", "synthetic-rotation-after");
        Assert.NotNull(original.EmbeddingModelId);
        Assert.Equal(original.EmbeddingModelId, rotated.EmbeddingModelId);
        Assert.Equal(original.Signature, rotated.Signature);
        Assert.NotEqual(original.EmbeddingModelId, Options("https://other.invalid/v1", "alpha", "3").EmbeddingModelId);
        Assert.NotEqual(original.EmbeddingModelId, Options("https://embedding.invalid/v1", "beta", "3").EmbeddingModelId);
        Assert.NotEqual(original.EmbeddingModelId, Options("https://embedding.invalid/v1", "alpha", "4").EmbeddingModelId);
    }

    /// <summary>Invalid destinations and credentials cannot enable a provider.</summary>
    [Theory]
    [InlineData("https://synthetic-user@embedding.invalid/v1", null, null)]
    [InlineData("https://embedding.invalid/v1?synthetic-secret=value", null, null)]
    [InlineData("http://localhost:11434/v1", null, null)]
    [InlineData("http://localhost:11434/v1", "true", "synthetic-bearer")]
    public void UnsafeProviderSettingsAreRejectedWithoutEchoingValues(string baseUrl, string? allowPrivateHttp, string? key)
    {
        var error = Assert.Throws<InvalidOperationException>(() => Options(baseUrl, "alpha", "3", key, allowPrivateHttp));
        Assert.DoesNotContain("synthetic", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(baseUrl, error.Message, StringComparison.Ordinal);
    }

    /// <summary>Constructs settings using fixed synthetic values without reading operator environment variables.</summary>
    private static DeepEnrichmentOptions Options(string baseUrl, string model, string dimensions, string? key = null, string? allowPrivateHttp = null)
    {
        var configuration = new Dictionary<string, string?>
        {
            ["Revision"] = "5",
            ["Embeddings:BaseUrl"] = baseUrl,
            ["Embeddings:Model"] = model,
            ["Embeddings:Dimensions"] = dimensions,
            ["Embeddings:ApiKey"] = key,
            ["Embeddings:AllowPrivateHttp"] = allowPrivateHttp,
        };
        return new DeepEnrichmentOptions(configuration.GetValueOrDefault);
    }
}
