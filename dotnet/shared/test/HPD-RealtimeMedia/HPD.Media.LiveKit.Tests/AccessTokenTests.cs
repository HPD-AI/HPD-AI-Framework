#nullable enable

using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace HPD.Media.LiveKit.Tests;

/// <summary>
/// Access tokens (design T-S9 section 6.5) checked against the server's verifier rules
/// (livekit-protocol <c>verifier.go</c>, <c>grants.go</c>, <c>accesstoken.go</c>): HS256 only, the signature over the
/// API secret, <c>iss</c> = API key, <c>exp</c> required, <c>nbf</c> honored with a one-minute leeway, and the grants under
/// the JSON names the server reads.
/// </summary>
public sealed partial class AccessTokenTests
{
    private const string ApiKey = "APIdevkey";
    private const string ApiSecret = "a-secret-of-at-least-thirty-two-characters!!";
    private static readonly DateTimeOffset Now = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Token_PassesTheServerVerifier_WithEveryClaim()
    {
        var options = new LiveKitTokenOptions
        {
            Identity = "hpd-agent-0a1b2c3d",
            Name = "Agent",
            Kind = LiveKitParticipantKind.Agent,
            Metadata = "{\"role\":\"assistant\"}",
            Attributes = new Dictionary<string, string> { ["lang"] = "en", ["tier"] = "gold" },
            Video = new LiveKitVideoGrant
            {
                RoomJoin = true,
                Room = "support-1",
                CanPublish = true,
                CanSubscribe = true,
                CanPublishData = false,
                CanUpdateOwnMetadata = true,
                CanPublishSources = [LiveKitTrackSource.Microphone, LiveKitTrackSource.ScreenShareAudio],
                Hidden = true,
                RoomCreate = true,
                RoomList = true,
                RoomAdmin = true
            },
            Sip = new LiveKitSipGrant { Admin = true, Call = true },
            TimeToLive = TimeSpan.FromHours(2)
        };

        string token = LiveKitAccessToken.Create(new LiveKitApiCredentials(ApiKey, ApiSecret), options, new FixedTime(Now));
        JsonElement claims = ServerVerifier.Verify(token, ApiKey, ApiSecret, Now);

        Assert.Equal(ApiKey, claims.GetProperty("iss").GetString());
        Assert.Equal("hpd-agent-0a1b2c3d", claims.GetProperty("sub").GetString());
        Assert.Equal(Now.AddSeconds(-10).ToUnixTimeSeconds(), claims.GetProperty("nbf").GetInt64());
        Assert.Equal(Now.AddHours(2).ToUnixTimeSeconds(), claims.GetProperty("exp").GetInt64());
        Assert.Equal(Now.ToUnixTimeSeconds(), claims.GetProperty("iat").GetInt64());
        Assert.Equal("Agent", claims.GetProperty("name").GetString());
        Assert.Equal("agent", claims.GetProperty("kind").GetString());
        Assert.Equal("{\"role\":\"assistant\"}", claims.GetProperty("metadata").GetString());
        Assert.Equal("en", claims.GetProperty("attributes").GetProperty("lang").GetString());
        Assert.Equal("gold", claims.GetProperty("attributes").GetProperty("tier").GetString());

        JsonElement video = claims.GetProperty("video");
        Assert.True(video.GetProperty("roomJoin").GetBoolean());
        Assert.Equal("support-1", video.GetProperty("room").GetString());
        Assert.True(video.GetProperty("canPublish").GetBoolean());
        Assert.True(video.GetProperty("canSubscribe").GetBoolean());
        Assert.False(video.GetProperty("canPublishData").GetBoolean());
        Assert.True(video.GetProperty("canUpdateOwnMetadata").GetBoolean());
        Assert.Equal(["microphone", "screen_share_audio"], video.GetProperty("canPublishSources").EnumerateArray().Select(e => e.GetString()));
        Assert.True(video.GetProperty("hidden").GetBoolean());
        Assert.True(video.GetProperty("roomCreate").GetBoolean());
        Assert.True(video.GetProperty("roomList").GetBoolean());
        Assert.True(video.GetProperty("roomAdmin").GetBoolean());
        JsonElement sip = claims.GetProperty("sip");
        Assert.True(sip.GetProperty("admin").GetBoolean());
        Assert.True(sip.GetProperty("call").GetBoolean());
    }

    [Fact]
    public void UnsetGrants_AreLeftOut_SoTheServerAppliesItsDefaults()
    {
        string token = LiveKitAccessToken.Create(
            new LiveKitApiCredentials(ApiKey, ApiSecret),
            new LiveKitTokenOptions { Identity = "a", Video = new LiveKitVideoGrant { RoomJoin = true, Room = "r", CanPublishSources = [] } },
            new FixedTime(Now));
        JsonElement claims = ServerVerifier.Verify(token, ApiKey, ApiSecret, Now);
        JsonElement video = claims.GetProperty("video");

        Assert.Equal(["room", "roomJoin"], video.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));
        Assert.False(claims.TryGetProperty("name", out _));
        Assert.False(claims.TryGetProperty("kind", out _));
        Assert.False(claims.TryGetProperty("metadata", out _));
        Assert.False(claims.TryGetProperty("attributes", out _));
        Assert.False(claims.TryGetProperty("sip", out _));
        Assert.Equal(Now.AddHours(6).ToUnixTimeSeconds(), claims.GetProperty("exp").GetInt64());
    }

    [Fact]
    public void ServerApiToken_HasNoSubject()
    {
        string token = LiveKitAccessToken.Create(
            new LiveKitApiCredentials(ApiKey, ApiSecret),
            new LiveKitTokenOptions { Video = new LiveKitVideoGrant { RoomAdmin = true, Room = "r", RoomCreate = true }, TimeToLive = TimeSpan.FromMinutes(10) },
            new FixedTime(Now));
        JsonElement claims = ServerVerifier.Verify(token, ApiKey, ApiSecret, Now);
        Assert.False(claims.TryGetProperty("sub", out _));
        Assert.True(claims.GetProperty("video").GetProperty("roomAdmin").GetBoolean());
    }

    [Theory]
    [InlineData(LiveKitParticipantKind.Standard, "standard")]
    [InlineData(LiveKitParticipantKind.Ingress, "ingress")]
    [InlineData(LiveKitParticipantKind.Egress, "egress")]
    [InlineData(LiveKitParticipantKind.Sip, "sip")]
    [InlineData(LiveKitParticipantKind.Agent, "agent")]
    [InlineData(LiveKitParticipantKind.Connector, "connector")]
    [InlineData(LiveKitParticipantKind.Bridge, "bridge")]
    public void Kind_IsTheLowerCaseProtocolName(LiveKitParticipantKind kind, string expected) =>
        Assert.Equal(expected, LiveKitAccessToken.KindName(kind));

    [Fact]
    public void Token_IsBase64UrlWithoutPadding_AndHs256()
    {
        string token = LiveKitAccessToken.Create(new LiveKitApiCredentials(ApiKey, ApiSecret), new LiveKitTokenOptions { Identity = "ü-identity" }, new FixedTime(Now));
        string[] parts = token.Split('.');
        Assert.Equal(3, parts.Length);
        Assert.All(parts, part => Assert.Matches("^[A-Za-z0-9_-]+$", part));
        using JsonDocument header = JsonDocument.Parse(Base64Url.DecodeFromChars(parts[0]));
        Assert.Equal("HS256", header.RootElement.GetProperty("alg").GetString());
        Assert.Equal("JWT", header.RootElement.GetProperty("typ").GetString());
        Assert.Equal("ü-identity", ServerVerifier.Verify(token, ApiKey, ApiSecret, Now).GetProperty("sub").GetString());
    }

    [Fact]
    public void Verifier_RejectsAnotherSecret_ATamperedPayload_AndAnotherIssuer()
    {
        string token = LiveKitAccessToken.Create(new LiveKitApiCredentials(ApiKey, ApiSecret), new LiveKitTokenOptions { Identity = "a" }, new FixedTime(Now));
        Assert.Throws<InvalidOperationException>(() => ServerVerifier.Verify(token, ApiKey, ApiSecret + "x", Now));
        Assert.Throws<InvalidOperationException>(() => ServerVerifier.Verify(token, "APIother", ApiSecret, Now));

        string[] parts = token.Split('.');
        string payload = Encoding.UTF8.GetString(Base64Url.DecodeFromChars(parts[1])).Replace("\"sub\":\"a\"", "\"sub\":\"b\"", StringComparison.Ordinal);
        string tampered = parts[0] + "." + Base64Url.EncodeToString(Encoding.UTF8.GetBytes(payload)) + "." + parts[2];
        Assert.Throws<InvalidOperationException>(() => ServerVerifier.Verify(tampered, ApiKey, ApiSecret, Now));
    }

    [Fact]
    public void Verifier_HonorsExpiryAndNotBefore_WithTheServersLeeway()
    {
        string token = LiveKitAccessToken.Create(new LiveKitApiCredentials(ApiKey, ApiSecret),
            new LiveKitTokenOptions { Identity = "a", TimeToLive = TimeSpan.FromMinutes(5) }, new FixedTime(Now));
        ServerVerifier.Verify(token, ApiKey, ApiSecret, Now.AddMinutes(5).AddSeconds(59));
        Assert.Throws<InvalidOperationException>(() => ServerVerifier.Verify(token, ApiKey, ApiSecret, Now.AddMinutes(6).AddSeconds(1)));

        // nbf is ten seconds in the past: a server whose clock is behind by up to 70 s accepts the token at once.
        ServerVerifier.Verify(token, ApiKey, ApiSecret, Now.AddSeconds(-70));
        Assert.Throws<InvalidOperationException>(() => ServerVerifier.Verify(token, ApiKey, ApiSecret, Now.AddSeconds(-71)));
    }

    [Fact]
    public void Options_AreValidated()
    {
        var credentials = new LiveKitApiCredentials(ApiKey, ApiSecret);
        Assert.Throws<ArgumentException>(() => LiveKitAccessToken.Create(credentials, new LiveKitTokenOptions { Video = new LiveKitVideoGrant { RoomJoin = true, Room = "r" } }));
        Assert.Throws<ArgumentException>(() => LiveKitAccessToken.Create(credentials, new LiveKitTokenOptions { Identity = "a", Video = new LiveKitVideoGrant { RoomJoin = true } }));
        Assert.Throws<ArgumentOutOfRangeException>(() => LiveKitAccessToken.Create(credentials, new LiveKitTokenOptions { Identity = "a", TimeToLive = TimeSpan.Zero }));
        Assert.Throws<ArgumentException>(() => LiveKitAccessToken.Create(credentials, new LiveKitTokenOptions { Identity = "a", Kind = LiveKitParticipantKind.Unknown }));
        Assert.Throws<ArgumentException>(() => new LiveKitApiCredentials("", ApiSecret));
        Assert.Throws<ArgumentException>(() => new LiveKitApiCredentials(ApiKey, ""));
    }

    [Fact]
    public void Secrets_AreNeverPrinted()
    {
        var credentials = new LiveKitApiCredentials(ApiKey, ApiSecret);
        Assert.DoesNotContain(ApiSecret, credentials.ToString(), StringComparison.Ordinal);
        Assert.Contains(ApiKey, credentials.ToString(), StringComparison.Ordinal);

        var room = new LiveKitRoomOptions
        {
            Url = new Uri("wss://lk.example.test"),
            Token = "eyJ.secret-token.sig",
            PeerConnection = null!
        };
        Assert.DoesNotContain("secret-token", room.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void Identities_ArePrefixedWithEightRandomHexDigits()
    {
        string[] identities = [.. Enumerable.Range(0, 50).Select(_ => LiveKitAccessToken.CreateIdentity("hpd-agent"))];
        Assert.All(identities, identity => Assert.Matches(IdentityPattern(), identity));
        Assert.Equal(identities.Length, identities.Distinct().Count());
        Assert.Throws<ArgumentException>(() => LiveKitAccessToken.CreateIdentity(" "));
    }

    [GeneratedRegex("^hpd-agent-[0-9a-f]{8}$")]
    private static partial Regex IdentityPattern();

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    /// <summary>
    /// The server's token verification (livekit-protocol <c>auth/verifier.go</c>): parse without verifying, require the
    /// HS256 method, verify the signature with the secret of the key named by <c>iss</c>, require <c>exp</c>, and check
    /// <c>exp</c> and <c>nbf</c> with a one-minute leeway (<c>tokenLeeway</c>).
    /// </summary>
    private static class ServerVerifier
    {
        private static readonly TimeSpan Leeway = TimeSpan.FromMinutes(1);

        public static JsonElement Verify(string token, string apiKey, string secret, DateTimeOffset now)
        {
            string[] parts = token.Split('.');
            if (parts.Length != 3)
            {
                throw new InvalidOperationException("Not a compact JWT.");
            }

            using JsonDocument header = JsonDocument.Parse(Base64Url.DecodeFromChars(parts[0]));
            if (header.RootElement.GetProperty("alg").GetString() != "HS256")
            {
                throw new InvalidOperationException("Key requires HS256.");
            }

            byte[] expected = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.ASCII.GetBytes(parts[0] + "." + parts[1]));
            if (!CryptographicOperations.FixedTimeEquals(expected, Base64Url.DecodeFromChars(parts[2])))
            {
                throw new InvalidOperationException("Signature is invalid.");
            }

            JsonElement claims = JsonDocument.Parse(Base64Url.DecodeFromChars(parts[1])).RootElement.Clone();
            if (claims.GetProperty("iss").GetString() != apiKey)
            {
                throw new InvalidOperationException("Issuer mismatch.");
            }

            if (!claims.TryGetProperty("exp", out JsonElement exp))
            {
                throw new InvalidOperationException("Token has no exp.");
            }

            long seconds = now.ToUnixTimeSeconds();
            if (seconds - (long)Leeway.TotalSeconds >= exp.GetInt64())
            {
                throw new InvalidOperationException("Token is expired.");
            }

            if (claims.TryGetProperty("nbf", out JsonElement nbf) && seconds + (long)Leeway.TotalSeconds < nbf.GetInt64())
            {
                throw new InvalidOperationException("Token is not valid yet.");
            }

            return claims;
        }
    }
}
