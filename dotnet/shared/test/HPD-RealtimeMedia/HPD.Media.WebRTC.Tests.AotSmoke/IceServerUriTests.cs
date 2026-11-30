#nullable enable

using System.Net;
using HPD.Media.Tests.Shared;
using HPD.Media.WebRTC;

namespace HPD.Media.WebRTC.Tests.AotSmoke;

/// <summary>ICE server URLs per RFC 7064 and RFC 7065: every valid form, the defaults, and every rejected form with its reason.</summary>
public sealed class IceServerUriTests
{
    [Theory]
    [InlineData("stun:stun.example.com", IceServerScheme.Stun, "stun.example.com", 3478, IceServerTransport.Udp)]
    [InlineData("stun:stun.example.com:19302", IceServerScheme.Stun, "stun.example.com", 19302, IceServerTransport.Udp)]
    [InlineData("stun:192.0.2.1", IceServerScheme.Stun, "192.0.2.1", 3478, IceServerTransport.Udp)]
    [InlineData("stun:[2001:db8::1]:3479", IceServerScheme.Stun, "2001:db8::1", 3479, IceServerTransport.Udp)]
    [InlineData("stuns:stun.example.com", IceServerScheme.Stuns, "stun.example.com", 5349, IceServerTransport.Tls)]
    [InlineData("turn:turn.example.com", IceServerScheme.Turn, "turn.example.com", 3478, IceServerTransport.Udp)]
    [InlineData("turn:turn.example.com:3479", IceServerScheme.Turn, "turn.example.com", 3479, IceServerTransport.Udp)]
    [InlineData("turn:turn.example.com?transport=udp", IceServerScheme.Turn, "turn.example.com", 3478, IceServerTransport.Udp)]
    [InlineData("turn:turn.example.com?transport=tcp", IceServerScheme.Turn, "turn.example.com", 3478, IceServerTransport.Tcp)]
    [InlineData("turn:turn.example.com:80?transport=tcp", IceServerScheme.Turn, "turn.example.com", 80, IceServerTransport.Tcp)]
    [InlineData("TURN:Turn.Example.com:3478?TRANSPORT=UDP", IceServerScheme.Turn, "Turn.Example.com", 3478, IceServerTransport.Udp)]
    [InlineData("turn:[2001:db8::2]", IceServerScheme.Turn, "2001:db8::2", 3478, IceServerTransport.Udp)]
    [InlineData("turn:[2001:db8::2]:3480?transport=tcp", IceServerScheme.Turn, "2001:db8::2", 3480, IceServerTransport.Tcp)]
    [InlineData("turns:turn.example.com", IceServerScheme.Turns, "turn.example.com", 5349, IceServerTransport.Tls)]
    [InlineData("turns:turn.example.com:443", IceServerScheme.Turns, "turn.example.com", 443, IceServerTransport.Tls)]
    [InlineData("turns:turn.example.com:443?transport=tcp", IceServerScheme.Turns, "turn.example.com", 443, IceServerTransport.Tls)]
    [InlineData("turns:[::1]:5349?transport=tcp", IceServerScheme.Turns, "::1", 5349, IceServerTransport.Tls)]
    [InlineData("turn:turn_1.internal-net.example", IceServerScheme.Turn, "turn_1.internal-net.example", 3478, IceServerTransport.Udp)]
    public void ValidForms_Parse(string text, IceServerScheme scheme, string host, int port, IceServerTransport transport)
    {
        Assert.True(IceServerUri.TryParse(text, out IceServerUri? uri, out string? error), error);
        Assert.Equal(scheme, uri.Scheme);
        Assert.Equal(host, uri.Host);
        Assert.Equal(port, uri.Port);
        Assert.Equal(transport, uri.Transport);
    }

    /// <summary>
    /// Regression: the query used to stay on the port, so the port did not parse and the whole text became the host.
    /// These are the forms LiveKit sends in its JoinResponse.
    /// </summary>
    [Fact]
    public void LiveKitForms_KeepTheTransportOffTheHostAndPort()
    {
        IceServerUri udp = IceServerUri.Parse(new Uri("turn:203.0.113.5:3478?transport=udp"));
        Assert.Equal((IceServerScheme.Turn, "203.0.113.5", 3478, IceServerTransport.Udp), (udp.Scheme, udp.Host, udp.Port, udp.Transport));
        Assert.Equal("turn:203.0.113.5:3478", udp.ToString());

        IceServerUri tls = IceServerUri.Parse(new Uri("turns:turn.example.com:443?transport=tcp"));
        Assert.Equal((IceServerScheme.Turns, "turn.example.com", 443, IceServerTransport.Tls), (tls.Scheme, tls.Host, tls.Port, tls.Transport));
        Assert.Equal("turns:turn.example.com:443", tls.ToString());
    }

    [Theory]
    [InlineData("", "is empty")]
    [InlineData("turn: host", "whitespace")]
    [InlineData("http://turn.example.com", "must start with stun:, stuns:, turn:, or turns:")]
    [InlineData("turn//host", "must start with")]
    [InlineData("turn://turn.example.com:3478", "'//' after the scheme")]
    [InlineData("turn:user:pass@turn.example.com", "user information")]
    [InlineData("turn:turn.example.com/path", "path or fragment")]
    [InlineData("turn:", "has no host")]
    [InlineData("turn::3478", "has no host")]
    [InlineData("turn:turn.example.com:", "no port")]
    [InlineData("turn:turn.example.com:0", "not a number from 1 to 65535")]
    [InlineData("turn:turn.example.com:65536", "not a number from 1 to 65535")]
    [InlineData("turn:turn.example.com:34x", "not a number from 1 to 65535")]
    [InlineData("turn:2001:db8::1", "IPv6 address without brackets")]
    [InlineData("turn:[2001:db8::1", "without its closing ']'")]
    [InlineData("turn:[turn.example.com]:3478", "not an IPv6 address")]
    [InlineData("turn:[192.0.2.1]", "not an IPv6 address")]
    [InlineData("turn:[2001:db8::1]3478", "only ':port' may follow")]
    [InlineData("turn:999.1.1.1", "not a valid IPv4 address")]
    [InlineData("turn:turn$.example.com", "contains '$'")]
    [InlineData("stun:stun.example.com?transport=udp", "take none (RFC 7064)")]
    [InlineData("turn:turn.example.com?transport=sctp", "must be udp or tcp")]
    [InlineData("turn:turn.example.com?foo=bar", "only ?transport=udp or ?transport=tcp")]
    [InlineData("turn:turn.example.com?transport=tcp&x=1", "must be udp or tcp")]
    [InlineData("turns:turn.example.com?transport=udp", "turns: over UDP (DTLS), which is not supported")]
    public void InvalidForms_AreRejectedWithTheReason(string text, string reason)
    {
        Assert.False(IceServerUri.TryParse(text, out IceServerUri? uri, out string? error));
        Assert.Null(uri);
        Assert.Contains(reason, error, StringComparison.Ordinal);
        Assert.Contains(reason, Assert.Throws<FormatException>(() => IceServerUri.Parse(text)).Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("turn:[2001:db8::1]:3478?transport=tcp", "turn:[2001:db8::1]:3478?transport=tcp")]
    [InlineData("turn:h?transport=udp", "turn:h:3478")]
    [InlineData("turns:h", "turns:h:5349")]
    [InlineData("stun:h", "stun:h:3478")]
    public void ToString_IsCanonical(string text, string canonical)
    {
        Assert.Equal(canonical, IceServerUri.Parse(text).ToString());
    }

    [Fact]
    public void OptionsValidation_RejectsAnInvalidUrlWithTheReason()
    {
        ArgumentException error = Assert.Throws<ArgumentException>(() => new FullIceDatagramPathFactory(Options(new IceServerOptions
        {
            Uri = new Uri("turn://turn.example.com:3478"),
            Username = "user",
            Credential = "secret"
        })));

        Assert.Contains("turn://turn.example.com:3478", error.Message, StringComparison.Ordinal);
        Assert.Contains("'//' after the scheme", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void OptionsValidation_RejectsTlsSettingsOnAServerThatIsNotTurns()
    {
        ArgumentException error = Assert.Throws<ArgumentException>(() => new FullIceDatagramPathFactory(Options(new IceServerOptions
        {
            Uri = new Uri("turn:turn.example.com?transport=tcp"),
            Username = "user",
            Credential = "secret",
            Tls = new TurnTlsOptions { RemoteCertificateValidation = (_, _, _, _) => true }
        })));

        Assert.Contains("only turns: servers take", error.Message, StringComparison.Ordinal);
    }

    /// <summary>Regression: with the query on the URL the relay used to be skipped, since the port did not parse.</summary>
    [Fact]
    public async Task Gathering_AllocatesOnATurnUrlWithTransportUdp()
    {
        await using var turn = new RelayingTurnServer();
        IceServerOptions withQuery = new()
        {
            Uri = new Uri($"turn:127.0.0.1:{turn.EndPoint.Port}?transport=udp"),
            Username = RelayingTurnServer.Username,
            Credential = RelayingTurnServer.Password
        };
        await using var factory = new FullIceDatagramPathFactory(Options(withQuery));

        List<IceCandidate> candidates = await TurnTransportTests.GatherAsync(factory);

        IceCandidate relay = Assert.Single(candidates, candidate => candidate.CandidateType == IceCandidateType.Relay);
        Assert.Equal(turn.RelayedEndPoints.Single(), relay.EndPoint);
    }

    private static IceDatagramPathOptions Options(IceServerOptions server) => new()
    {
        Mode = IceMode.Full,
        BindEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
        IceServers = new[] { server }
    };
}
