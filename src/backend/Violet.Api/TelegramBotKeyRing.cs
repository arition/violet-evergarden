using System.Security;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;

namespace Violet.Api;

/// <summary>Protects the owner's Telegram bot token for storage in PostgreSQL.</summary>
internal interface ITelegramBotKeyRing
{
    /// <summary>Whether the configured key directory exists. Data Protection creates the first key file there on save.</summary>
    bool IsAvailable { get; }

    /// <summary>Whether the configured key directory currently contains persisted Data Protection key files.</summary>
    bool HasStoredKeys { get; }

    /// <summary>Encrypts a bot token and verifies that the key directory holds persisted keys.</summary>
    byte[] Protect(string botToken);

    /// <summary>Decrypts a stored bot token using the Telegram key ring.</summary>
    string Unprotect(byte[] protectedBotToken);
}

/// <summary>Uses only the operator's Telegram key directory, even when the host has its own Data Protection keys.</summary>
internal sealed class TelegramBotKeyRing : ITelegramBotKeyRing
{
    private const string ConfigurationKey = "TelegramBot:OwnerSettings:KeyDirectory";
    private const string KeyFilePattern = "key-*.xml";
    private readonly string? keyDirectory;
    private readonly IDataProtector? tokenProtector;

    /// <summary>Reads <c>TelegramBot:OwnerSettings:KeyDirectory</c>, which must be an absolute path when set.</summary>
    public TelegramBotKeyRing(IConfiguration configuration)
    {
        keyDirectory = configuration[ConfigurationKey];
        if (keyDirectory is null)
        {
            return;
        }
        if (!Path.IsPathFullyQualified(keyDirectory))
        {
            throw new InvalidOperationException($"{ConfigurationKey} must be an absolute path.");
        }
        tokenProtector = DataProtectionProvider
            .Create(new DirectoryInfo(keyDirectory), builder => builder.SetApplicationName("Violet.TelegramBot"))
            .CreateProtector("TelegramBotToken");
    }

    /// <inheritdoc />
    public bool IsAvailable => tokenProtector is not null && Directory.Exists(keyDirectory);

    /// <inheritdoc />
    public bool HasStoredKeys
    {
        get
        {
            try
            {
                return IsAvailable && Directory.EnumerateFiles(keyDirectory!, KeyFilePattern).Any();
            }
            catch (Exception exception) when (IsKeyStorageFailure(exception))
            {
                return false;
            }
        }
    }

    /// <inheritdoc />
    public byte[] Protect(string botToken)
    {
        var protector = RequireProtector();
        var plaintext = Encoding.UTF8.GetBytes(botToken);
        try
        {
            var protectedBotToken = protector.Protect(plaintext);
            RequireStoredKeys();
            return protectedBotToken;
        }
        catch (Exception exception) when (IsKeyStorageFailure(exception))
        {
            throw new TelegramBotKeyUnavailableException();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    /// <inheritdoc />
    public string Unprotect(byte[] protectedBotToken)
    {
        var protector = RequireProtector();
        byte[]? plaintext = null;
        try
        {
            RequireStoredKeys();
            plaintext = protector.Unprotect(protectedBotToken);
            return Encoding.UTF8.GetString(plaintext);
        }
        catch (Exception exception) when (IsKeyStorageFailure(exception))
        {
            throw new TelegramBotKeyUnavailableException();
        }
        finally
        {
            if (plaintext is not null)
            {
                CryptographicOperations.ZeroMemory(plaintext);
            }
        }
    }

    /// <summary>Verifies that the key directory exists so Data Protection never creates a missing mount path.</summary>
    private IDataProtector RequireProtector() => IsAvailable ? tokenProtector! : throw new TelegramBotKeyUnavailableException();

    /// <summary>Rejects cached in-memory keys if the operator removes the key files while the process is running.</summary>
    private void RequireStoredKeys()
    {
        if (!HasStoredKeys)
        {
            throw new TelegramBotKeyUnavailableException();
        }
    }

    /// <summary>Matches cryptographic and filesystem errors raised when key storage fails.</summary>
    private static bool IsKeyStorageFailure(Exception exception) =>
        exception is CryptographicException or IOException or UnauthorizedAccessException or SecurityException;
}

/// <summary>The Telegram key ring cannot safely store or read the bot token.</summary>
internal sealed class TelegramBotKeyUnavailableException : Exception;
