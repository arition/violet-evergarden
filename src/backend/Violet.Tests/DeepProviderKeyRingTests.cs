using System.Text;
using Microsoft.Extensions.Configuration;
using Violet.Api;
using Violet.Infrastructure.Enrichment;
using Xunit;
using static Violet.Tests.OwnerAuthTestHost;

namespace Violet.Tests;

/// <summary>Exercises Data Protection key persistence, endpoint binding, and fail-closed storage checks in isolated directories.</summary>
public sealed class DeepProviderKeyRingTests
{
    private const string Provider = "vision";
    private const string BaseUrl = "https://provider.invalid/v1/";
    private const string ApiKey = "synthetic-api-key";

    /// <summary>When unconfigured, keys persist under the active profile layout and remain readable across restarts.</summary>
    [Theory]
    [InlineData(null, false, "ASP.NET")]
    [InlineData("", true, ".aspnet")]
    public void DefaultKeysSurviveRestart(string? configuredDirectory, bool useUnixHome, string profileFolder)
    {
        using var profileRoot = new KeyDirectory();
        var configuration = CreateConfiguration(configuredDirectory);
        var localApplicationData = useUnixHome ? string.Empty : profileRoot.Path;

        var keyRing = new DeepProviderKeyRing(configuration, localApplicationData, profileRoot.Path);
        Assert.True(keyRing.IsAvailable);
        var ciphertext = keyRing.Protect(Provider, BaseUrl, ApiKey);

        var expectedKeyDirectory = Path.Combine(profileRoot.Path, profileFolder, "DataProtection-Keys");
        Assert.NotEmpty(Directory.EnumerateFiles(expectedKeyDirectory, "key-*.xml"));

        var reopenedKeyRing = new DeepProviderKeyRing(configuration, localApplicationData, profileRoot.Path);
        Assert.Equal(ApiKey, reopenedKeyRing.Unprotect(Provider, BaseUrl, ciphertext));
    }

    /// <summary>An explicit directory overrides profile defaults, creates missing folders, and binds ciphertext to its provider and URL.</summary>
    [Fact]
    public void CreatesExplicitDirectoryAndBindsKeyToEndpoint()
    {
        using var parentDirectory = new KeyDirectory();
        using var otherDirectory = new KeyDirectory();
        var explicitKeyDirectory = Path.Combine(parentDirectory.Path, "custom", "keys");
        var configuration = CreateConfiguration(explicitKeyDirectory);

        var keyRing = new DeepProviderKeyRing(configuration, otherDirectory.Path, otherDirectory.Path);
        Assert.True(keyRing.IsAvailable);
        var ciphertext = keyRing.Protect(Provider, BaseUrl, ApiKey);

        Assert.DoesNotContain(ApiKey, Encoding.UTF8.GetString(ciphertext), StringComparison.Ordinal);
        Assert.NotEmpty(Directory.EnumerateFiles(explicitKeyDirectory, "key-*.xml"));
        Assert.Empty(Directory.EnumerateFiles(otherDirectory.Path, "key-*.xml", SearchOption.AllDirectories));

        var reopenedKeyRing = new DeepProviderKeyRing(configuration, otherDirectory.Path, otherDirectory.Path);
        Assert.Equal(ApiKey, reopenedKeyRing.Unprotect(Provider, BaseUrl, ciphertext));
        Assert.Throws<DeepProviderKeyUnavailableException>(() => reopenedKeyRing.Unprotect("embeddings", BaseUrl, ciphertext));
        Assert.Throws<DeepProviderKeyUnavailableException>(() => reopenedKeyRing.Unprotect(Provider, "https://other.invalid/", ciphertext));
    }

    /// <summary>Malformed or relative configured paths fail immediately instead of falling back to profile storage.</summary>
    [Theory]
    [InlineData("relative")]
    [InlineData("./keys")]
    public void RejectsRelativeConfiguration(string invalidDirectory) =>
        Assert.Throws<InvalidOperationException>(() => new DeepProviderKeyRing(CreateConfiguration(invalidDirectory)));

    /// <summary>Configured paths containing invalid characters fail immediately.</summary>
    [Fact]
    public void RejectsMalformedPathCharacters()
    {
        using var parentDirectory = new KeyDirectory();
        var malformedDirectory = parentDirectory.Path + "\0";

        Assert.Throws<InvalidOperationException>(() => new DeepProviderKeyRing(CreateConfiguration(malformedDirectory)));
    }

    /// <summary>An obstructed directory or missing user profile disables key operations without falling back to in-memory keys.</summary>
    [Fact]
    public void UnavailableStorageDisablesKeyOperations()
    {
        using var workspace = new KeyDirectory();
        var occupiedFilePath = Path.Combine(workspace.Path, "occupied-file");
        File.WriteAllText(occupiedFilePath, "occupied");

        AssertUnavailable(new DeepProviderKeyRing(CreateConfiguration(occupiedFilePath), workspace.Path, null));
        AssertUnavailable(new DeepProviderKeyRing(CreateConfiguration(null), occupiedFilePath, workspace.Path));
        AssertUnavailable(new DeepProviderKeyRing(CreateConfiguration(null), string.Empty, null));
    }

    /// <summary>Deleting persisted key files or the key directory blocks cached in-memory keys in the running process.</summary>
    [Fact]
    public void MissingKeyFilesPreventCachedKeyUse()
    {
        using var parentDirectory = new KeyDirectory();
        var keyDirectory = Path.Combine(parentDirectory.Path, "keys");
        var keyRing = new DeepProviderKeyRing(CreateConfiguration(keyDirectory));
        var ciphertext = keyRing.Protect(Provider, BaseUrl, ApiKey);

        foreach (var keyFile in Directory.GetFiles(keyDirectory, "key-*.xml"))
        {
            File.Delete(keyFile);
        }

        Assert.Throws<DeepProviderKeyUnavailableException>(() => keyRing.Unprotect(Provider, BaseUrl, ciphertext));
        Assert.Throws<DeepProviderKeyUnavailableException>(() => keyRing.Protect(Provider, BaseUrl, ApiKey));

        Directory.Delete(keyDirectory, recursive: true);
        AssertUnavailable(keyRing);
    }

    /// <summary>Verifies that an unavailable key ring reports false and rejects both encryption and decryption.</summary>
    private static void AssertUnavailable(DeepProviderKeyRing keyRing)
    {
        Assert.False(keyRing.IsAvailable);
        Assert.Throws<DeepProviderKeyUnavailableException>(() => keyRing.Protect(Provider, BaseUrl, ApiKey));
        Assert.Throws<DeepProviderKeyUnavailableException>(() => keyRing.Unprotect(Provider, BaseUrl, []));
    }

    /// <summary>Builds an in-memory configuration containing only the Deep Enrichment key directory setting.</summary>
    private static IConfiguration CreateConfiguration(string? keyDirectory) => new ConfigurationManager
    {
        ["DeepEnrichment:OwnerSettings:KeyDirectory"] = keyDirectory,
    };
}
