#nullable enable

using System.Net;
using HPD.Audio.Calls;
using HPD.Media.Sip;
using HPD.Media.Transport;
using static HPD.Audio.Sip.Tests.Endpoint.EndpointKit;

namespace HPD.Audio.Sip.Tests.Endpoint;

/// <summary>
/// T-S8 design 7.1: one public address (<see cref="SipEndpointOptions.PublicAddress"/>) fills signaling and media and refuses
/// contradictions; <see cref="SipListenerOptions.Many(IPEndPoint, SipTransportProtocol[])"/> builds one listener per transport.
/// </summary>
public sealed class SipPublicAddressTests
{
    private static readonly IPEndPoint Wildcard5060 = new(IPAddress.Any, 5060);

    // ---- PublicAddress ----

    [Fact]
    public async Task AnIpAddress_FillsEveryListenersPublicHost_AndTheAdvertisedMediaAddress()
    {
        await using var host = new AudioCallHost((_, _) => Task.CompletedTask);
        var endpoint = new SipEndpoint(host, Options(SipListenerOptions.Many(Wildcard5060, SipTransportProtocol.Udp, SipTransportProtocol.Tcp)) with
        {
            PublicAddress = "203.0.113.7"
        });

        SipEndpointOptions effective = endpoint.EffectiveOptions;
        Assert.All(effective.Listeners, listener => Assert.Equal("203.0.113.7", listener.PublicHost));
        Assert.Equal(IPAddress.Parse("203.0.113.7"), effective.Calls.AdvertisedAddress);
        await endpoint.DisposeAsync();
    }

    [Fact]
    public async Task AnIpAddress_FillsTheMediaOfTrunksWithTheirOwnMedia()
    {
        await using var host = new AudioCallHost((_, _) => Task.CompletedTask);
        var trunk = new SipTrunk { Name = "pbx", Inbound = new SipInboundTrunk(), Media = new SipAudioCallOptions() };
        var endpoint = new SipEndpoint(host, Options([Listener(SipTransportProtocol.Udp)]) with { PublicAddress = "203.0.113.7", Trunks = [trunk] });

        Assert.Equal(IPAddress.Parse("203.0.113.7"), endpoint.CallOptionsOfTrunk("pbx").AdvertisedAddress);
        await endpoint.DisposeAsync();
    }

    [Fact]
    public async Task ExplicitValuesThatAgree_AreKept()
    {
        await using var host = new AudioCallHost((_, _) => Task.CompletedTask);
        var endpoint = new SipEndpoint(host, Options([Listener(SipTransportProtocol.Udp) with { PublicHost = "203.0.113.7" }]) with
        {
            PublicAddress = "203.0.113.7",
            Calls = CallOptions with { AdvertisedAddress = IPAddress.Parse("203.0.113.7") }
        });

        Assert.Equal("203.0.113.7", endpoint.EffectiveOptions.Listeners[0].PublicHost);
        await endpoint.DisposeAsync();
    }

    [Fact]
    public async Task AListenerPublicHostThatDisagrees_Throws()
    {
        await using var host = new AudioCallHost((_, _) => Task.CompletedTask);
        ArgumentException error = Assert.Throws<ArgumentException>(() => new SipEndpoint(host, Options([Listener(SipTransportProtocol.Udp) with { PublicHost = "198.51.100.9" }]) with
        {
            PublicAddress = "203.0.113.7"
        }));

        Assert.Equal("options.PublicAddress", error.ParamName);
        Assert.Contains("198.51.100.9", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnAdvertisedAddressThatDisagrees_Throws_ForTheEndpointAndForATrunk()
    {
        await using var host = new AudioCallHost((_, _) => Task.CompletedTask);
        ArgumentException endpointError = Assert.Throws<ArgumentException>(() => new SipEndpoint(host, Options([Listener(SipTransportProtocol.Udp)]) with
        {
            PublicAddress = "203.0.113.7",
            Calls = CallOptions with { AdvertisedAddress = IPAddress.Parse("198.51.100.9") }
        }));
        Assert.Equal("options.PublicAddress", endpointError.ParamName);
        Assert.Contains("Calls.AdvertisedAddress", endpointError.Message, StringComparison.Ordinal);

        var trunk = new SipTrunk { Name = "pbx", Inbound = new SipInboundTrunk(), Media = new SipAudioCallOptions { AdvertisedAddress = IPAddress.Parse("198.51.100.9") } };
        ArgumentException trunkError = Assert.Throws<ArgumentException>(() => new SipEndpoint(host, Options([Listener(SipTransportProtocol.Udp)]) with
        {
            PublicAddress = "203.0.113.7",
            Trunks = [trunk]
        }));
        Assert.Contains("Trunk 'pbx' Media", trunkError.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AHostName_GoesIntoSignalingOnly_AndNeedsAnIpForWildcardMedia()
    {
        await using var host = new AudioCallHost((_, _) => Task.CompletedTask);

        // Wildcard media and no advertised address: media cannot use a host name.
        ArgumentException error = Assert.Throws<ArgumentException>(() => new SipEndpoint(host, Options([Listener(SipTransportProtocol.Udp)]) with
        {
            PublicAddress = "sip.example.com",
            Calls = CallOptions with { BindAddress = IPAddress.Any, AdvertisedAddress = null }
        }));
        Assert.Contains("host name", error.Message, StringComparison.Ordinal);
        Assert.Contains("AdvertisedAddress", error.Message, StringComparison.Ordinal);

        // With the media address given, the host name fills signaling and media keeps its own address.
        var endpoint = new SipEndpoint(host, Options([Listener(SipTransportProtocol.Udp)]) with
        {
            PublicAddress = "sip.example.com",
            Calls = CallOptions with { BindAddress = IPAddress.Any, AdvertisedAddress = IPAddress.Parse("203.0.113.7") }
        });
        Assert.Equal("sip.example.com", endpoint.EffectiveOptions.Listeners[0].PublicHost);
        Assert.Equal(IPAddress.Parse("203.0.113.7"), endpoint.EffectiveOptions.Calls.AdvertisedAddress);
        await endpoint.DisposeAsync();

        // Media bound to a specific address advertises that address; the host name is signaling only.
        var bound = new SipEndpoint(host, Options([Listener(SipTransportProtocol.Udp)]) with
        {
            PublicAddress = "sip.example.com",
            Calls = CallOptions with { BindAddress = IPAddress.Loopback, AdvertisedAddress = null }
        });
        Assert.Null(bound.EffectiveOptions.Calls.AdvertisedAddress);
        await bound.DisposeAsync();
    }

    [Fact]
    public async Task AHostNamePublicHost_ComparesWithoutCaseOrTrailingDot()
    {
        await using var host = new AudioCallHost((_, _) => Task.CompletedTask);
        var endpoint = new SipEndpoint(host, Options([Listener(SipTransportProtocol.Udp) with { PublicHost = "SIP.Example.com." }]) with
        {
            PublicAddress = "sip.example.com",
            Calls = CallOptions with { BindAddress = IPAddress.Loopback }
        });

        Assert.Equal("SIP.Example.com.", endpoint.EffectiveOptions.Listeners[0].PublicHost);
        await endpoint.DisposeAsync();
    }

    [Theory]
    [InlineData("0.0.0.0")]
    [InlineData("::")]
    [InlineData("224.0.0.1")]
    [InlineData("255.255.255.255")]
    [InlineData("sip:203.0.113.7")]
    [InlineData("203.0.113.7:5060")]
    [InlineData("bad host")]
    [InlineData("")]
    public async Task AnInvalidPublicAddress_Throws(string value)
    {
        await using var host = new AudioCallHost((_, _) => Task.CompletedTask);
        ArgumentException error = Assert.Throws<ArgumentException>(() => new SipEndpoint(host, Options([Listener(SipTransportProtocol.Udp)]) with { PublicAddress = value }));
        Assert.Equal("options.PublicAddress", error.ParamName);
    }

    [Fact]
    public async Task AStartedEndpoint_AdvertisesThePublicAddressInItsListeners()
    {
        await using EndpointNode node = await EndpointNode.StartAsync("public", configure: o => o with { PublicAddress = "203.0.113.7" });
        Assert.Equal("203.0.113.7", node.Endpoint.Stack.Listeners[0].PublicHost);
    }

    // ---- SipListenerOptions.Many ----

    [Fact]
    public void Many_BuildsOneListenerPerTransportOnOneAddress()
    {
        IReadOnlyList<SipListenerOptions> listeners = SipListenerOptions.Many(Wildcard5060, SipTransportProtocol.Udp, SipTransportProtocol.Tcp);

        Assert.Equal([SipTransportProtocol.Udp, SipTransportProtocol.Tcp], listeners.Select(listener => listener.Protocol));
        Assert.All(listeners, listener => Assert.Equal(Wildcard5060, listener.EndPoint));
        Assert.All(listeners, listener => Assert.Null(listener.Tls));
    }

    [Fact]
    public void Many_PutsTlsOn5061WhenThePortIs5060()
    {
        var tls = new SipTlsServerOptions { Certificate = Certificate };
        IReadOnlyList<SipListenerOptions> listeners = SipListenerOptions.Many(Wildcard5060, tls, SipTransportProtocol.Udp, SipTransportProtocol.Tcp, SipTransportProtocol.Tls);

        SipListenerOptions secure = listeners.Single(listener => listener.Protocol == SipTransportProtocol.Tls);
        Assert.Equal(new IPEndPoint(IPAddress.Any, 5061), secure.EndPoint);
        Assert.Same(tls, secure.Tls);
        Assert.All(listeners.Where(listener => listener.Protocol != SipTransportProtocol.Tls), listener => Assert.Equal(5060, listener.EndPoint.Port));
    }

    [Fact]
    public void Many_PutsTlsOnTheGivenPort_OrOnTheSamePortWithoutTcp()
    {
        var tls = new SipTlsServerOptions { Certificate = Certificate };
        var endPoint = new IPEndPoint(IPAddress.Loopback, 5080);

        IReadOnlyList<SipListenerOptions> given = SipListenerOptions.Many(endPoint, tls, 5081, SipTransportProtocol.Tcp, SipTransportProtocol.Tls);
        Assert.Equal(5081, given.Single(listener => listener.Protocol == SipTransportProtocol.Tls).EndPoint.Port);

        IReadOnlyList<SipListenerOptions> withUdp = SipListenerOptions.Many(endPoint, tls, SipTransportProtocol.Udp, SipTransportProtocol.Tls);
        Assert.All(withUdp, listener => Assert.Equal(5080, listener.EndPoint.Port));

        IReadOnlyList<SipListenerOptions> ephemeral = SipListenerOptions.Many(new IPEndPoint(IPAddress.Loopback, 0), tls, SipTransportProtocol.Tcp, SipTransportProtocol.Tls);
        Assert.All(ephemeral, listener => Assert.Equal(0, listener.EndPoint.Port));
    }

    [Fact]
    public void Many_RefusesTcpAndTlsOnOnePort()
    {
        var tls = new SipTlsServerOptions { Certificate = Certificate };
        ArgumentException error = Assert.Throws<ArgumentException>(() =>
            SipListenerOptions.Many(new IPEndPoint(IPAddress.Loopback, 5080), tls, SipTransportProtocol.Tcp, SipTransportProtocol.Tls));
        Assert.Contains("5080", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Many_RefusesNoTransport_ADuplicate_AnUndefinedOne_AndMisplacedTls()
    {
        var tls = new SipTlsServerOptions { Certificate = Certificate };
        Assert.Throws<ArgumentException>(() => SipListenerOptions.Many(Wildcard5060));
        Assert.Throws<ArgumentException>(() => SipListenerOptions.Many(Wildcard5060, SipTransportProtocol.Udp, SipTransportProtocol.Udp));
        Assert.Throws<ArgumentException>(() => SipListenerOptions.Many(Wildcard5060, (SipTransportProtocol)42));
        Assert.Throws<ArgumentException>(() => SipListenerOptions.Many(Wildcard5060, SipTransportProtocol.Tls));
        Assert.Throws<ArgumentException>(() => SipListenerOptions.Many(Wildcard5060, tls, SipTransportProtocol.Udp));
        Assert.Throws<ArgumentOutOfRangeException>(() => SipListenerOptions.Many(Wildcard5060, tls, 70000, SipTransportProtocol.Tls));
        Assert.Throws<ArgumentNullException>(() => SipListenerOptions.Many(null!, SipTransportProtocol.Udp));
    }

    [Fact]
    public async Task Many_ListenersStartAnEndpoint()
    {
        await using EndpointNode node = await EndpointNode.StartAsync("many", configure: o => o with
        {
            Listeners = SipListenerOptions.Many(new IPEndPoint(IPAddress.Loopback, 0), SipTransportProtocol.Udp, SipTransportProtocol.Tcp)
        });

        Assert.Equal([SipTransportProtocol.Udp, SipTransportProtocol.Tcp], node.Endpoint.Stack.Listeners.Select(listener => listener.Protocol));
    }

    private static SipEndpointOptions Options(IReadOnlyList<SipListenerOptions> listeners) =>
        EndpointKit.Options(SipTransportProtocol.Udp) with { Listeners = listeners, Calls = CallOptions with { Ports = new UdpPortRange(40000, 40100) } };
}
