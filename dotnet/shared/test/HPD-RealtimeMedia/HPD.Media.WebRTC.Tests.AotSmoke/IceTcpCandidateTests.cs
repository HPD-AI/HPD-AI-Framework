#nullable enable

using System.Buffers;
using System.Net;
using HPD.Media.Sdp;
using HPD.Media.WebRTC;

namespace HPD.Media.WebRTC.Tests.AotSmoke;

/// <summary>
/// ICE-TCP candidates (RFC 6544 section 4.5): the <c>tcptype</c> grammar with the RFC's own Appendix C lines, writing them
/// back, which remote ones a description keeps, and the local <c>tcp active</c> candidate an agent offers per policy.
/// </summary>
public sealed class IceTcpCandidateTests
{
    public static TheoryData<string, IceTcpType, IceCandidateType, int, uint> Rfc6544Examples => new()
    {
        // RFC 6544 Appendix C, the first offer (lines joined).
        { "candidate:1 1 TCP 2128609279 10.0.1.1 9 typ host tcptype active", IceTcpType.Active, IceCandidateType.Host, 9, 2128609279u },
        { "candidate:2 1 TCP 2124414975 10.0.1.1 8998 typ host tcptype passive", IceTcpType.Passive, IceCandidateType.Host, 8998, 2124414975u },
        { "candidate:3 1 TCP 2120220671 10.0.1.1 8999 typ host tcptype so", IceTcpType.SimultaneousOpen, IceCandidateType.Host, 8999, 2120220671u },
        { "candidate:4 1 TCP 1688207359 192.0.2.3 9 typ srflx raddr 10.0.1.1 rport 9 tcptype active", IceTcpType.Active, IceCandidateType.ServerReflexive, 9, 1688207359u },
        { "candidate:5 1 TCP 1684013055 192.0.2.3 45664 typ srflx raddr 10.0.1.1 rport 8998 tcptype passive", IceTcpType.Passive, IceCandidateType.ServerReflexive, 45664, 1684013055u },
        { "candidate:6 1 TCP 1692401663 192.0.2.3 45687 typ srflx raddr 10.0.1.1 rport 8999 tcptype so", IceTcpType.SimultaneousOpen, IceCandidateType.ServerReflexive, 45687, 1692401663u }
    };

    [Theory]
    [MemberData(nameof(Rfc6544Examples))]
    public void Rfc6544AppendixCLines_Parse_WithTheirTcpType(string line, IceTcpType tcpType, IceCandidateType type, int port, uint priority)
    {
        Assert.True(IceCandidateParser.TryParse(line, "0", out IceCandidate candidate, out IceCandidateRejectReason reason));
        Assert.Equal(IceCandidateRejectReason.None, reason);
        Assert.Equal("TCP", candidate.Transport);
        Assert.True(candidate.IsTcp);
        Assert.Equal(tcpType, candidate.TcpType);
        Assert.Equal(type, candidate.CandidateType);
        Assert.Equal(port, candidate.EndPoint!.Port);
        Assert.Equal(priority, candidate.Priority);

        // tcptype is a typed member, not an unknown extension.
        foreach (IceCandidateAttribute attribute in candidate.ExtensionAttributes.Span)
        {
            Assert.NotEqual("tcptype", attribute.Name, StringComparer.OrdinalIgnoreCase);
        }
    }

    [Theory]
    [MemberData(nameof(Rfc6544Examples))]
    public void Rfc6544AppendixCLines_RoundTrip_WithRelatedAddressBeforeTcpType(string line, IceTcpType tcpType, IceCandidateType type, int port, uint priority)
    {
        _ = (tcpType, type, port, priority);
        Assert.True(IceCandidateParser.TryParse(line, null, out IceCandidate candidate, out _));
        var writer = new ArrayBufferWriter<char>();

        Assert.True(IceCandidateParser.TryWrite(candidate, writer));

        // The transport is written in lower case, as browsers do; the grammar is case-insensitive.
        Assert.Equal(line.Replace(" TCP ", " tcp ", StringComparison.Ordinal), new string(writer.WrittenSpan));
    }

    [Fact]
    public void BrowserTcpLine_KeepsItsOtherExtensions_AfterTcpType()
    {
        const string Line = "candidate:3 1 tcp 1518280447 192.0.2.44 9 typ host tcptype active generation 0 network-id 1";

        Assert.True(IceCandidateParser.TryParse(Line, null, out IceCandidate candidate, out _));
        Assert.Equal(IceTcpType.Active, candidate.TcpType);
        Assert.Equal(["generation", "network-id"], candidate.ExtensionAttributes.ToArray().Select(a => a.Name));
        var writer = new ArrayBufferWriter<char>();
        Assert.True(IceCandidateParser.TryWrite(candidate, writer));
        Assert.Equal(Line, new string(writer.WrittenSpan));
    }

    [Theory]
    [InlineData("candidate:1 1 tcp 1518280447 192.0.2.44 9 typ host")]
    [InlineData("candidate:1 1 tcp 1518280447 192.0.2.44 9 typ host tcptype")]
    [InlineData("candidate:1 1 tcp 1518280447 192.0.2.44 9 typ host tcptype listen")]
    [InlineData("candidate:1 1 tcp 1518280447 192.0.2.44 9 typ host tcptype active tcptype passive")]
    [InlineData("candidate:1 1 tcp 1518280447 192.0.2.44 0 typ host tcptype passive")]
    [InlineData("candidate:1 1 tcp 1518280447 abc.local 7881 typ host tcptype passive")]
    public void MalformedTcpCandidates_AreInvalidSyntax(string line)
    {
        Assert.False(IceCandidateParser.TryParse(line, null, out _, out IceCandidateRejectReason reason));
        Assert.Equal(IceCandidateRejectReason.InvalidSyntax, reason);
    }

    [Fact]
    public void Writer_RefusesInconsistentTcpCandidates()
    {
        var udpWithTcpType = new IceCandidate
        {
            Foundation = "1", ComponentId = 1, Transport = "UDP", TcpType = IceTcpType.Passive, Priority = 1,
            EndPoint = new IPEndPoint(IPAddress.Loopback, 5000), CandidateType = IceCandidateType.Host
        };
        IceCandidate tcpWithoutType = udpWithTcpType with { Transport = "TCP", TcpType = IceTcpType.None };

        Assert.False(IceCandidateParser.TryWrite(udpWithTcpType, new ArrayBufferWriter<char>()));
        Assert.False(IceCandidateParser.TryWrite(tcpWithoutType, new ArrayBufferWriter<char>()));
    }

    [Fact]
    public void Description_KeepsTcpPassive_AndIgnoresTcpActiveAndSo()
    {
        string sdp = """
v=0
o=- 1 1 IN IP4 127.0.0.1
s=-
t=0 0
a=group:BUNDLE 0
a=ice-ufrag:remoteUfrag1
a=ice-pwd:remotePassword1
a=fingerprint:sha-256 01:23:45:67:89:AB:CD:EF
m=audio 9 UDP/TLS/RTP/SAVPF 111
c=IN IP4 0.0.0.0
a=mid:0
a=sendrecv
a=rtcp-mux
a=rtpmap:111 opus/48000/2
a=setup:actpass
a=candidate:1 1 udp 2130706431 127.0.0.1 50000 typ host
a=candidate:2 1 tcp 1671430143 127.0.0.1 7881 typ host tcptype passive
a=candidate:3 1 tcp 1671430142 127.0.0.1 9 typ host tcptype active
a=candidate:4 1 tcp 1671430141 127.0.0.1 7882 typ host tcptype so
a=candidate:5 1 sctp 1671430140 127.0.0.1 7883 typ host

""".ReplaceLineEndings("\r\n");

        Assert.True(WebRtcSdpNegotiation.TryParse(
            new WebRtcSessionDescription { Type = WebRtcSessionDescriptionType.Answer, Sdp = sdp },
            new SdpParser(),
            out WebRtcParsedSessionDescription parsed,
            out _));
        WebRtcMediaDescription media = Assert.Single(parsed.MediaDescriptions.ToArray());

        IceCandidate[] usable = media.IceCandidates.ToArray();
        Assert.Equal(2, usable.Length);
        Assert.Equal("UDP", usable[0].Transport);
        Assert.Equal(IceTcpType.Passive, usable[1].TcpType);
        Assert.Equal(7881, usable[1].EndPoint!.Port);
        Assert.Equal(3, media.IgnoredCandidateCount);
    }

    [Fact]
    public async Task Enabled_OffersATcpActiveHostCandidate_OnPort9_BelowTheUdpHost()
    {
        await using var factory = new PublicHostFullIceDatagramPathFactory(Options(IceTcpPolicy.Enabled));
        IceCandidateEvent[] local = await LocalCandidatesAsync(factory);

        Assert.Equal(2, local.Length);
        IceCandidate udp = local[0].Candidate;
        IceCandidate tcp = local[1].Candidate;
        Assert.Equal("UDP", udp.Transport);
        Assert.Equal("TCP", tcp.Transport);
        Assert.Equal(IceTcpType.Active, tcp.TcpType);
        Assert.Equal(IceCandidateType.Host, tcp.CandidateType);
        Assert.Equal(new IPEndPoint(udp.EndPoint!.Address, 9), tcp.EndPoint);
        Assert.NotEqual(udp.Foundation, tcp.Foundation);

        // RFC 6544 section 4.2: local preference 2^13 * 6 (active) + 8191, below every UDP type preference.
        Assert.Equal((90u << 24) | (((6u << 13) | 8191u) << 8) | 255u, tcp.Priority);
        Assert.True(tcp.Priority < udp.Priority);
        Assert.Matches(@"^candidate:tcp1 1 tcp \d+ [0-9.]+ 9 typ host tcptype active$", local[1].SignalingCandidate.Candidate);
    }

    [Theory]
    [InlineData(IceTcpPolicy.Disabled, IceGatheringPolicy.All, IceMode.PublicHostFull)]
    [InlineData(IceTcpPolicy.Enabled, IceGatheringPolicy.RelayOnly, IceMode.PublicHostFull)]
    [InlineData(IceTcpPolicy.Enabled, IceGatheringPolicy.All, IceMode.IceLite)]
    public async Task NoTcpCandidate_WhenDisabled_RelayOnly_OrLite(IceTcpPolicy tcp, IceGatheringPolicy gathering, IceMode mode)
    {
        await using var factory = new PublicHostFullIceDatagramPathFactory(Options(tcp, gathering, mode));

        Assert.DoesNotContain(await LocalCandidatesAsync(factory), e => e.Candidate.IsTcp);
    }

    [Fact]
    public async Task RemoteTcpCandidates_AreAcceptedOnlyWhenPassive_AndOnlyWithIceTcp()
    {
        IceCandidate passive = Remote(IceTcpType.Passive, 7881);
        await using (var enabled = new PublicHostFullIceDatagramPathFactory(Options(IceTcpPolicy.Enabled)))
        {
            _ = await LocalCandidatesAsync(enabled);
            await enabled.AddRemoteCandidateAsync(passive);
            await enabled.AddRemoteCandidateAsync(Remote(IceTcpType.Active, 9));
            await enabled.AddRemoteCandidateAsync(Remote(IceTcpType.SimultaneousOpen, 7882));
            IceCandidateEvent[] events = Drain(enabled);
            Assert.Equal(IceCandidateEventKind.RemoteCandidateAccepted, events[0].Kind);
            Assert.All(events[1..], e => Assert.Equal(IceCandidateRejectReason.UnsupportedTransport, e.RejectReason));
            Assert.Equal(3, events.Length);
        }

        await using var disabled = new PublicHostFullIceDatagramPathFactory(Options(IceTcpPolicy.Disabled));
        _ = await LocalCandidatesAsync(disabled);
        await disabled.AddRemoteCandidateAsync(passive);
        IceCandidateEvent rejected = Assert.Single(Drain(disabled));
        Assert.Equal(IceCandidateEventKind.CandidateRejected, rejected.Kind);
        Assert.Equal(IceCandidateRejectReason.UnsupportedTransport, rejected.RejectReason);
    }

    [Fact]
    public void UndefinedPolicy_IsRefused()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new PublicHostFullIceDatagramPathFactory(Options((IceTcpPolicy)7)));
    }

    internal static IceDatagramPathOptions Options(
        IceTcpPolicy tcp,
        IceGatheringPolicy gathering = IceGatheringPolicy.All,
        IceMode mode = IceMode.PublicHostFull) => new()
    {
        Mode = mode,
        BindEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
        GatheringPolicy = gathering,
        TcpPolicy = tcp
    };

    private static IceCandidate Remote(IceTcpType type, int port) => new()
    {
        Foundation = "t" + port.ToString(System.Globalization.CultureInfo.InvariantCulture),
        ComponentId = 1,
        Transport = "TCP",
        TcpType = type,
        Priority = 1_671_430_143,
        EndPoint = new IPEndPoint(IPAddress.Loopback, port),
        CandidateType = IceCandidateType.Host
    };

    private static async Task<IceCandidateEvent[]> LocalCandidatesAsync(IIceDatagramPathFactory factory)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var found = new List<IceCandidateEvent>();
        while (await factory.ReadCandidateEventAsync(timeout.Token) is { } next && next.Kind != IceCandidateEventKind.LocalCandidateGatheringComplete)
        {
            if (next.Kind == IceCandidateEventKind.LocalCandidateDiscovered)
            {
                found.Add(next);
            }
        }

        return [.. found];
    }

    private static IceCandidateEvent[] Drain(PublicHostFullIceDatagramPathFactory factory)
    {
        var events = new List<IceCandidateEvent>();
        while (factory.TryReadCandidateEvent(out IceCandidateEvent next))
        {
            events.Add(next);
        }

        return [.. events];
    }
}
