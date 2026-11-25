using System.Buffers.Binary;
using System.Formats.Cbor;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Xunit;
using static Violet.Tests.OwnerAuthTestHost;

namespace Violet.Tests;

/// <summary>Exercises browser-shaped WebAuthn ceremonies with a test-only P-256 authenticator.</summary>
public sealed class OwnerPasskeyEndpointsTests
{
    /// <summary>Requires fresh MFA and the original session for registration, then signs in with only the stored passkey.</summary>
    [Fact]
    public async Task PasskeyRegistrationBindsReauthenticationAndPasskeyLoginSurvivesRestart()
    {
        await using var database = await OwnerBootstrapTestDatabase.CreateAsync();
        using var keyRing = new KeyDirectory();
        var clock = new AuthClock();
        using var authenticator = new TestPasskey();
        await using (var app = Create(database, clock, keyRing.Path))
        {
            using var owner = new Browser(app);
            using var other = new Browser(app);
            await AssertStatusAsync(HttpStatusCode.Unauthorized,
                owner.PostAsync("/passkey/register/options", new { password = Password }));
            await AssertStatusAsync(HttpStatusCode.NoContent, owner.PostAsync("/login", new { password = Password }));
            await AssertStatusAsync(HttpStatusCode.NoContent, other.PostAsync("/login", new { password = Password }));
            var totp = await EnrollTotpAsync(owner, clock);
            clock.Advance(TimeSpan.FromSeconds(60));
            var code = totp.ComputeTotp(clock.GetUtcNow().UtcDateTime);
            await AssertStatusAsync(HttpStatusCode.Unauthorized,
                owner.PostAsync("/passkey/register/options", new { password = Password }));
            await AssertStatusAsync(HttpStatusCode.Unauthorized,
                owner.PostAsync("/passkey/register/options", new { password = "wrong-fixture-password", totpCode = code }));
            var options = await ReadOptionsAsync(owner.PostAsync("/passkey/register/options", new { password = Password, totpCode = code }));
            Assert.Equal("violet.test", options.GetProperty("rp").GetProperty("id").GetString());
            var selection = options.GetProperty("authenticatorSelection");
            Assert.Equal("required", selection.GetProperty("residentKey").GetString());
            Assert.Equal("required", selection.GetProperty("userVerification").GetString());
            await AssertStatusAsync(HttpStatusCode.Unauthorized,
                other.PostAsync("/passkey/register/options", new { password = Password, totpCode = code }));

            var registration = authenticator.Register(options);
            var continuation = Assert.IsType<string>(owner[RegistrationCookie]);
            other[RegistrationCookie] = continuation;
            await AssertStatusAsync(HttpStatusCode.Unauthorized, other.PostAsync("/passkey/register/verify", registration));
            await AssertStatusAsync(HttpStatusCode.NoContent, owner.PostAsync("/passkey/register/verify", registration));
            owner[RegistrationCookie] = continuation;
            await AssertStatusAsync(HttpStatusCode.Unauthorized, owner.PostAsync("/passkey/register/verify", registration));
        }

        await using var restarted = Create(database, clock, keyRing.Path);
        using var browser = new Browser(restarted);
        using var otherBrowser = new Browser(restarted);
        var assertionOptions = await ReadOptionsAsync(browser.PostAsync("/passkey/assert/options"));
        Assert.Equal("required", assertionOptions.GetProperty("userVerification").GetString());
        Assert.Equal(0, assertionOptions.GetProperty("allowCredentials").GetArrayLength());
        var assertion = authenticator.Assert(assertionOptions, counter: 1);
        var assertionCookie = Assert.IsType<string>(browser[AssertionCookie]);
        await AssertStatusAsync(HttpStatusCode.Unauthorized, otherBrowser.PostAsync("/passkey/assert/verify", assertion));
        await AssertStatusAsync(HttpStatusCode.NoContent, browser.PostAsync("/passkey/assert/verify", assertion));
        await AssertStatusAsync(HttpStatusCode.NoContent, browser.GetSessionAsync());
        otherBrowser[AssertionCookie] = assertionCookie;
        await AssertStatusAsync(HttpStatusCode.Unauthorized, otherBrowser.PostAsync("/passkey/assert/verify", assertion));
        Assert.Null(otherBrowser[SessionCookie]);

        var nextOptions = await ReadOptionsAsync(otherBrowser.PostAsync("/passkey/assert/options"));
        await AssertStatusAsync(HttpStatusCode.Unauthorized,
            otherBrowser.PostAsync("/passkey/assert/verify", authenticator.Assert(nextOptions, counter: 1)));
        Assert.Null(otherBrowser[SessionCookie]);
    }

    /// <summary>Rejects validly signed test responses when UV, RP binding, challenge, user handle or expiry is wrong.</summary>
    [Fact]
    public async Task AssertionRejectsResponsesOutsideTheIssuedCeremony()
    {
        await using var database = await OwnerBootstrapTestDatabase.CreateAsync();
        var clock = new AuthClock();
        await using var app = Create(database, clock);
        using var browser = new Browser(app);
        using var authenticator = new TestPasskey();
        await AssertStatusAsync(HttpStatusCode.NoContent, browser.PostAsync("/login", new { password = Password }));
        var registrationOptions = await ReadOptionsAsync(browser.PostAsync("/passkey/register/options", new { password = Password }));
        await AssertStatusAsync(HttpStatusCode.NoContent, browser.PostAsync("/passkey/register/verify", authenticator.Register(registrationOptions)));
        await AssertStatusAsync(HttpStatusCode.NoContent, browser.PostAsync("/logout"));

        var uv = await ReadOptionsAsync(browser.PostAsync("/passkey/assert/options"));
        await AssertStatusAsync(HttpStatusCode.Unauthorized,
            browser.PostAsync("/passkey/assert/verify", authenticator.Assert(uv, counter: 1, isUserVerified: false)));
        await AssertStatusAsync(HttpStatusCode.Unauthorized,
            browser.PostAsync("/passkey/assert/verify", authenticator.Assert(uv, counter: 1)));
        var otherOrigin = await ReadOptionsAsync(browser.PostAsync("/passkey/assert/options"));
        await AssertStatusAsync(HttpStatusCode.Unauthorized,
            browser.PostAsync("/passkey/assert/verify", authenticator.Assert(otherOrigin, counter: 1, origin: "https://other.violet.test")));
        var differentRp = await ReadOptionsAsync(browser.PostAsync("/passkey/assert/options"));
        await AssertStatusAsync(HttpStatusCode.Unauthorized,
            browser.PostAsync("/passkey/assert/verify", authenticator.Assert(differentRp, counter: 1, rpId: "other.violet.test")));
        var incorrectOwner = await ReadOptionsAsync(browser.PostAsync("/passkey/assert/options"));
        await AssertStatusAsync(HttpStatusCode.Unauthorized,
            browser.PostAsync("/passkey/assert/verify", authenticator.Assert(incorrectOwner, counter: 1, handle: new byte[16])));
        var expired = await ReadOptionsAsync(browser.PostAsync("/passkey/assert/options"));
        clock.Advance(TimeSpan.FromMinutes(4));
        await AssertStatusAsync(HttpStatusCode.Unauthorized,
            browser.PostAsync("/passkey/assert/verify", authenticator.Assert(expired, counter: 1)));
        var abandoned = await ReadOptionsAsync(browser.PostAsync("/passkey/assert/options"));
        _ = await ReadOptionsAsync(browser.PostAsync("/passkey/assert/options"));
        await AssertStatusAsync(HttpStatusCode.Unauthorized,
            browser.PostAsync("/passkey/assert/verify", authenticator.Assert(abandoned, counter: 1)));
        Assert.Null(browser[SessionCookie]);
        await AssertStatusAsync(HttpStatusCode.Unauthorized, browser.GetSessionAsync());
    }

    /// <summary>Reads the WebAuthn options as a browser would.</summary>
    private static async Task<JsonElement> ReadOptionsAsync(Task<HttpResponseMessage> pending)
    {
        using var response = await pending;
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        return await response.Content.ReadFromJsonAsync<JsonElement>(TestCancellation);
    }

    /// <summary>Generates test credentials and signs the server's options without a physical authenticator.</summary>
    private sealed class TestPasskey : IDisposable
    {
        private readonly ECDsa privateKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        private readonly byte[] credentialId = RandomNumberGenerator.GetBytes(32);
        private byte[]? userHandle;

        /// <summary>Returns a discoverable credential with the WebAuthn none attestation format.</summary>
        internal object Register(JsonElement options)
        {
            userHandle = WebEncoders.Base64UrlDecode(options.GetProperty("user").GetProperty("id").GetString()!);
            var coseKey = WritePublicKey();
            var credentialLength = new byte[2];
            BinaryPrimitives.WriteUInt16BigEndian(credentialLength, (ushort)credentialId.Length);
            var rpId = options.GetProperty("rp").GetProperty("id").GetString()!;
            byte[] authData = [.. AuthenticatorData(rpId, flags: 0x45, counter: 0), .. new byte[16], .. credentialLength, .. credentialId, .. coseKey];
            var attestation = new CborWriter();
            attestation.WriteStartMap(3);
            attestation.WriteTextString("fmt");
            attestation.WriteTextString("none");
            attestation.WriteTextString("attStmt");
            attestation.WriteStartMap(0);
            attestation.WriteEndMap();
            attestation.WriteTextString("authData");
            attestation.WriteByteString(authData);
            attestation.WriteEndMap();
            return Credential(new
            {
                clientDataJSON = WebEncoders.Base64UrlEncode(ClientData("webauthn.create", options, Origin)),
                attestationObject = WebEncoders.Base64UrlEncode(attestation.Encode()),
                transports = new[] { "internal" },
            });
        }

        /// <summary>Signs an assertion for the options using the key generated by this test authenticator.</summary>
        internal object Assert(JsonElement options, uint counter, bool isUserVerified = true, string origin = Origin, string? rpId = null, byte[]? handle = null)
        {
            var clientData = ClientData("webauthn.get", options, origin);
            var authData = AuthenticatorData(rpId ?? options.GetProperty("rpId").GetString()!, isUserVerified ? (byte)5 : (byte)1, counter);
            byte[] signed = [.. authData, .. SHA256.HashData(clientData)];
            var signature = privateKey.SignData(signed, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
            return Credential(new
            {
                clientDataJSON = WebEncoders.Base64UrlEncode(clientData),
                authenticatorData = WebEncoders.Base64UrlEncode(authData),
                signature = WebEncoders.Base64UrlEncode(signature),
                userHandle = WebEncoders.Base64UrlEncode(handle ?? userHandle!),
            });
        }

        /// <summary>Encodes the test public key as a COSE EC2 ES256 key.</summary>
        private byte[] WritePublicKey()
        {
            var point = privateKey.ExportParameters(false).Q;
            var cose = new CborWriter();
            cose.WriteStartMap(5);
            cose.WriteInt32(1);
            cose.WriteInt32(2);
            cose.WriteInt32(3);
            cose.WriteInt32(-7);
            cose.WriteInt32(-1);
            cose.WriteInt32(1);
            cose.WriteInt32(-2);
            cose.WriteByteString(point.X!);
            cose.WriteInt32(-3);
            cose.WriteByteString(point.Y!);
            cose.WriteEndMap();
            return cose.Encode();
        }

        /// <summary>Creates the browser's collected client data for the chosen ceremony.</summary>
        private static byte[] ClientData(string type, JsonElement options, string origin) =>
            JsonSerializer.SerializeToUtf8Bytes(new { type, challenge = options.GetProperty("challenge").GetString(), origin, crossOrigin = false });

        /// <summary>Creates the RP hash, flags and counter common to both WebAuthn response types.</summary>
        private static byte[] AuthenticatorData(string rpId, byte flags, uint counter)
        {
            byte[] data = [.. SHA256.HashData(Encoding.UTF8.GetBytes(rpId)), flags, 0, 0, 0, 0];
            BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(33), counter);
            return data;
        }

        /// <summary>Wraps authenticator output in the browser credential JSON shape.</summary>
        private object Credential(object response)
        {
            var id = WebEncoders.Base64UrlEncode(credentialId);
            return new { id, rawId = id, type = "public-key", response, clientExtensionResults = new { } };
        }

        /// <inheritdoc />
        public void Dispose() => privateKey.Dispose();
    }
}
