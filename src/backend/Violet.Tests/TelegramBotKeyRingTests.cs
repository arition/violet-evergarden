using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Violet.Api;
using Xunit;
using static Violet.Tests.OwnerAuthTestHost;

namespace Violet.Tests;

/// <summary>Exercises bot token encryption and Data Protection key directory checks.</summary>
public sealed class TelegramBotKeyRingTests
{
    private const string Token = "123456789:synthetic-not-a-telegram-credential";

    /// <summary>The first save persists a key file that another instance with the same directory can read.</summary>
    [Fact]
    public void TokenRoundTripsAcrossInstancesWithTheSameDirectory()
    {
        using var keys = new KeyDirectory();
        using var otherKeys = new KeyDirectory();
        var ring = CreateRing(keys.Path);
        Assert.True(ring.IsAvailable);

        var encrypted = ring.Protect(Token);

        Assert.DoesNotContain(Token, Encoding.UTF8.GetString(encrypted), StringComparison.Ordinal);
        Assert.NotEmpty(Directory.EnumerateFiles(keys.Path, "key-*.xml"));
        Assert.Equal(Token, CreateRing(keys.Path).Unprotect(encrypted));
        Assert.Throws<TelegramBotKeyUnavailableException>(() => CreateRing(otherKeys.Path).Unprotect(encrypted));
    }

    /// <summary>An unconfigured ring stays disabled through DI even when the host configures Data Protection.</summary>
    [Fact]
    public void UnconfiguredDirectoryDisablesTokenStorage()
    {
        using var hostKeys = new KeyDirectory();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddDataProtection().PersistKeysToFileSystem(new DirectoryInfo(hostKeys.Path));
        services.AddTelegramBot();
        using var provider = services.BuildServiceProvider(validateScopes: true);

        var ring = provider.GetRequiredService<ITelegramBotKeyRing>();

        Assert.Same(ring, provider.GetRequiredService<ITelegramBotKeyRing>());
        Assert.False(ring.IsAvailable);
        Assert.Throws<TelegramBotKeyUnavailableException>(() => ring.Protect(Token));
        Assert.Throws<TelegramBotKeyUnavailableException>(() => ring.Unprotect([]));
        Assert.Empty(Directory.EnumerateFiles(hostKeys.Path, "key-*.xml"));
    }

    /// <summary>The key ring never creates a missing or removed directory.</summary>
    [Fact]
    public void MissingOrRemovedDirectoryIsNotCreated()
    {
        using var parent = new KeyDirectory();
        var missingPath = Path.Combine(parent.Path, "missing");
        var missingRing = CreateRing(missingPath);

        Assert.False(missingRing.IsAvailable);
        Assert.Throws<TelegramBotKeyUnavailableException>(() => missingRing.Protect(Token));
        Assert.Throws<TelegramBotKeyUnavailableException>(() => missingRing.Unprotect([]));
        Assert.False(Directory.Exists(missingPath));

        var mountedPath = Path.Combine(parent.Path, "mounted");
        Directory.CreateDirectory(mountedPath);
        var mountedRing = CreateRing(mountedPath);
        var encrypted = mountedRing.Protect(Token);
        Directory.Delete(mountedPath, recursive: true);

        Assert.False(mountedRing.IsAvailable);
        Assert.Throws<TelegramBotKeyUnavailableException>(() => mountedRing.Unprotect(encrypted));
        Assert.Throws<TelegramBotKeyUnavailableException>(() => mountedRing.Protect(Token));
        Assert.False(Directory.Exists(mountedPath));
    }

    /// <summary>Rejects empty and relative key directory paths.</summary>
    [Theory]
    [InlineData("")]
    [InlineData("relative-keys")]
    [InlineData("./keys")]
    public void NonAbsoluteDirectoryIsRejected(string path) =>
        Assert.Throws<InvalidOperationException>(() => CreateRing(path));

    /// <summary>Deleting key files blocks cached in-memory keys from reading or encrypting tokens.</summary>
    [Fact]
    public void RemovingStoredKeysBlocksReadsAndWrites()
    {
        using var keys = new KeyDirectory();
        var ring = CreateRing(keys.Path);
        var encrypted = ring.Protect(Token);
        foreach (var file in Directory.GetFiles(keys.Path, "key-*.xml"))
        {
            File.Delete(file);
        }

        Assert.Throws<TelegramBotKeyUnavailableException>(() => ring.Unprotect(encrypted));
        var error = Assert.Throws<TelegramBotKeyUnavailableException>(() => ring.Protect(Token));
        Assert.DoesNotContain(Token, error.ToString(), StringComparison.Ordinal);
        Assert.Empty(Directory.EnumerateFiles(keys.Path, "key-*.xml"));
    }

    /// <summary>Corrupt or empty ciphertext raises the same safe error without inner cryptographic details.</summary>
    [Fact]
    public void CorruptTokenIsRejected()
    {
        using var keys = new KeyDirectory();
        var ring = CreateRing(keys.Path);
        var encrypted = ring.Protect(Token);
        encrypted[^1] ^= 1;

        var tamperedError = Assert.Throws<TelegramBotKeyUnavailableException>(() => ring.Unprotect(encrypted));
        Assert.Null(tamperedError.InnerException);
        Assert.Throws<TelegramBotKeyUnavailableException>(() => ring.Unprotect([]));
    }

    /// <summary>Creates a key ring bound to an in-memory configuration.</summary>
    private static ITelegramBotKeyRing CreateRing(string? path) => new TelegramBotKeyRing(new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { ["TelegramBot:OwnerSettings:KeyDirectory"] = path })
        .Build());
}
