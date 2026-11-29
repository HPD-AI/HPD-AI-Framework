#nullable enable

using System.Net;
using System.Net.Sockets;

namespace HPD.Media.Sip.Tests.Transport;

public sealed class SipLocalAddressesTests
{
    [Theory]
    [InlineData("0.0.0.0", true)]
    [InlineData("::", true)]
    [InlineData("::ffff:0.0.0.0", true)]
    [InlineData("::1", false)]
    [InlineData("127.0.0.1", false)]
    [InlineData("::ffff:127.0.0.1", false)]
    [InlineData("2001:db8::1", false)]
    public void RecognizesExactlyTheUnspecifiedAddresses(string address, bool unspecified)
    {
        // SIPSorcery's StartsWith("::") also matches ::1 (ss/core/SIP/SIPTransport.cs:801-875).
        Assert.Equal(unspecified, SipLocalAddresses.IsUnspecified(IPAddress.Parse(address)));
    }

    [Theory]
    [InlineData("224.0.0.1", true)]
    [InlineData("239.255.255.250", true)]
    [InlineData("255.255.255.255", true)]
    [InlineData("ff02::1", true)]
    [InlineData("::ffff:224.0.0.1", true)]
    [InlineData("192.0.2.1", false)]
    [InlineData("2001:db8::1", false)]
    public void RecognizesMulticastAndBroadcast(string address, bool expected)
    {
        Assert.Equal(expected, SipLocalAddresses.IsMulticastOrBroadcast(IPAddress.Parse(address)));
    }

    [Fact]
    public void RefusesPortZeroAndInterfaceDirectedBroadcasts()
    {
        var addresses = new SipLocalAddresses(new ManualClock(), TimeSpan.FromSeconds(60))
        {
            BroadcastLookup = () => [IPAddress.Parse("192.0.2.255")]
        };

        Assert.False(addresses.IsSendable(new IPEndPoint(IPAddress.Loopback, 0)));
        Assert.False(addresses.IsSendable(new IPEndPoint(IPAddress.Parse("192.0.2.255"), 5060)));
        Assert.False(addresses.IsSendable(new IPEndPoint(IPAddress.Parse("::ffff:192.0.2.255"), 5060)));
        Assert.True(addresses.IsSendable(new IPEndPoint(IPAddress.Parse("192.0.2.254"), 5060)));
        Assert.True(addresses.IsSendable(new IPEndPoint(IPAddress.IPv6Loopback, 5060)));
        Assert.Throws<SipTransportException>(() => addresses.ThrowIfNotSendable(new IPEndPoint(IPAddress.Any, 5060)));
    }

    [Fact]
    public void APublicHostWinsOverEveryOtherAddress()
    {
        var addresses = new SipLocalAddresses(new ManualClock(), TimeSpan.FromSeconds(60));
        var listener = new SipListener(
            "udp-0",
            new SipListenerOptions { Protocol = SipTransportProtocol.Udp, PublicHost = "[2001:db8::7]", PublicPort = 5080 },
            new IPEndPoint(IPAddress.Any, 5060));
        SipAdvertisedAddress advertised = addresses.GetAdvertised(listener, IPAddress.Parse("198.51.100.1"));
        Assert.Equal("2001:db8::7", advertised.Host);
        Assert.Equal(5080, advertised.Port);
        Assert.Same(listener, advertised.Listener);
    }

    [Fact]
    public void ASpecificBindingIsAdvertisedAsIs()
    {
        var addresses = new SipLocalAddresses(new ManualClock(), TimeSpan.FromSeconds(60)) { RouteLookup = _ => throw new InvalidOperationException("no lookup expected") };
        var listener = new SipListener("udp-0", TransportTest.Udp(IPAddress.Parse("192.0.2.5"), 5070), new IPEndPoint(IPAddress.Parse("192.0.2.5"), 5070));
        SipAdvertisedAddress advertised = addresses.GetAdvertised(listener, IPAddress.Parse("198.51.100.1"));
        Assert.Equal("192.0.2.5", advertised.Host);
        Assert.Equal(5070, advertised.Port);
    }

    [Fact]
    public void AWildcardBindingAdvertisesTheRoutedAddressCachedPerPrefix()
    {
        var clock = new ManualClock();
        int lookups = 0;
        var addresses = new SipLocalAddresses(clock, TimeSpan.FromSeconds(60))
        {
            RouteLookup = destination =>
            {
                lookups++;
                return destination.AddressFamily == AddressFamily.InterNetwork ? IPAddress.Parse("10.0.0.9") : IPAddress.Parse("2001:db8::9");
            }
        };

        var listener = new SipListener("udp-0", TransportTest.Udp(IPAddress.Any, 5060), new IPEndPoint(IPAddress.Any, 5060));
        Assert.Equal("10.0.0.9", addresses.GetAdvertised(listener, IPAddress.Parse("198.51.100.1")).Host);
        Assert.Equal("10.0.0.9", addresses.GetAdvertised(listener, IPAddress.Parse("198.51.100.200")).Host);
        Assert.Equal(1, lookups);   // same /24
        _ = addresses.GetAdvertised(listener, IPAddress.Parse("198.51.101.1"));
        Assert.Equal(2, lookups);   // another /24
        clock.Advance(TimeSpan.FromSeconds(61));
        _ = addresses.GetAdvertised(listener, IPAddress.Parse("198.51.100.1"));
        Assert.Equal(3, lookups);   // expired

        var v6 = new SipListener("udp-1", TransportTest.Udp(IPAddress.IPv6Any, 5060), new IPEndPoint(IPAddress.IPv6Any, 5060));
        Assert.Equal("2001:db8::9", addresses.GetAdvertised(v6, IPAddress.Parse("2001:db8:1:2::1")).Host);
        Assert.Equal("2001:db8::9", addresses.GetAdvertised(v6, IPAddress.Parse("2001:db8:1:2::ffff")).Host);
        Assert.Equal(4, lookups);   // same /64
    }

    [Fact]
    public void NeverAdvertisesAnUnspecifiedAddress()
    {
        var addresses = new SipLocalAddresses(new ManualClock(), TimeSpan.FromSeconds(60)) { RouteLookup = _ => IPAddress.Any };
        var listener = new SipListener("udp-0", TransportTest.Udp(IPAddress.Any, 5060), new IPEndPoint(IPAddress.Any, 5060));
        string host = addresses.GetAdvertised(listener, IPAddress.Parse("198.51.100.1")).Host;
        Assert.False(SipLocalAddresses.IsUnspecified(IPAddress.Parse(host)));

        var noRoute = new SipLocalAddresses(new ManualClock(), TimeSpan.FromSeconds(60)) { RouteLookup = _ => null };
        string fallback = noRoute.GetAdvertised(listener, IPAddress.Parse("198.51.100.1")).Host;
        Assert.False(SipLocalAddresses.IsUnspecified(IPAddress.Parse(fallback)));
        Assert.NotEqual("0.0.0.0", noRoute.GetAdvertised(listener, null).Host);
    }

    [Fact]
    public void LoopbackDestinationsUseLoopback()
    {
        var addresses = new SipLocalAddresses(new ManualClock(), TimeSpan.FromSeconds(60)) { RouteLookup = _ => throw new InvalidOperationException() };
        Assert.Equal(IPAddress.Loopback, addresses.GetSourceAddress(AddressFamily.InterNetwork, IPAddress.Parse("127.0.0.5")));
        Assert.Equal(IPAddress.IPv6Loopback, addresses.GetSourceAddress(AddressFamily.InterNetworkV6, IPAddress.IPv6Loopback));
    }

    [Fact]
    public void TheRealRouteLookupFindsALocalAddress()
    {
        var addresses = new SipLocalAddresses(TimeProvider.System, TimeSpan.FromSeconds(60));
        IPAddress source = addresses.GetSourceAddress(AddressFamily.InterNetwork, IPAddress.Parse("192.0.2.1"));
        Assert.Equal(AddressFamily.InterNetwork, source.AddressFamily);
        Assert.False(SipLocalAddresses.IsUnspecified(source));
    }

    [Fact]
    public void FormatsHostsWithoutBracketsOrZones()
    {
        var addresses = new SipLocalAddresses(new ManualClock(), TimeSpan.FromSeconds(60));
        Assert.Equal("fe80::1", addresses.FormatHost(IPAddress.Parse("fe80::1%4")));
        Assert.Equal("192.0.2.1", addresses.FormatHost(IPAddress.Parse("::ffff:192.0.2.1")));
        Assert.Same(addresses.FormatHost(IPAddress.Parse("192.0.2.1")), addresses.FormatHost(IPAddress.Parse("192.0.2.1")));
    }

    [Fact]
    public void ListenerOptionsAreValidated()
    {
        Assert.Throws<ArgumentException>(() => TransportTest.Options(new SipListenerOptions { Protocol = SipTransportProtocol.Tls }).Validate());
        Assert.Throws<ArgumentException>(() => TransportTest.Options(TransportTest.Udp() with { PublicHost = "0.0.0.0" }).Validate());
        Assert.Throws<ArgumentException>(() => TransportTest.Options(TransportTest.Udp() with { PublicHost = "[::]" }).Validate());
        Assert.Throws<ArgumentException>(() => TransportTest.Options(TransportTest.Udp() with { PublicHost = "a b" }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => TransportTest.Options(TransportTest.Udp() with { PublicPort = 0 }).Validate());
        Assert.Throws<ArgumentException>(() => TransportTest.Options(TransportTest.Udp(IPAddress.Parse("224.0.0.1"))).Validate());
        Assert.Throws<ArgumentException>(() => TransportTest.Options(TransportTest.Udp(IPAddress.Parse("::ffff:127.0.0.1"))).Validate());
        Assert.Throws<ArgumentException>(() => TransportTest.Options(TransportTest.Udp() with { Tls = new SipTlsServerOptions { Certificate = TestCertificates.Authority } }).Validate());
        Assert.Throws<ArgumentException>(() => new SipTransportOptions { Listeners = [] }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (TransportTest.Options(TransportTest.Udp()) with { MaxConnectionReceiveBytes = 1000 }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (TransportTest.Options(TransportTest.Udp()) with { StreamKeepAliveInterval = TimeSpan.Zero }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (TransportTest.Options(TransportTest.Udp()) with { MaxConnectionsPerRemoteAddress = 2_000 }).Validate());
        TransportTest.Options(TransportTest.Udp() with { PublicHost = "sip.example.test", PublicPort = 5080 }).Validate();
    }

    [Fact]
    public async Task SelectsTheListenerBoundToTheRoutedAddress()
    {
        SipListenerOptions wildcard = TransportTest.Udp(IPAddress.Any);
        SipListenerOptions loopback = TransportTest.Udp(IPAddress.Loopback);
        await using SipTransportManager manager = SipTransportManager.Create(TransportTest.Options(wildcard, loopback));
        SipListener? chosen = manager.SelectListener(SipTransportProtocol.Udp, AddressFamily.InterNetwork, IPAddress.Loopback);
        Assert.NotNull(chosen);
        Assert.Equal(IPAddress.Loopback, chosen!.BoundEndPoint.Address);
        Assert.True(manager.SelectListener(SipTransportProtocol.Udp, AddressFamily.InterNetwork, IPAddress.Parse("192.0.2.1"))!.IsWildcard);
        Assert.Null(manager.SelectListener(SipTransportProtocol.Tcp, AddressFamily.InterNetwork, IPAddress.Loopback));
        Assert.Null(manager.SelectListener(SipTransportProtocol.Udp, AddressFamily.InterNetworkV6, IPAddress.IPv6Loopback));

        // Contact for TCP without a TCP listener comes from a listener of the same family.
        SipAdvertisedAddress contact = manager.GetAdvertisedAddress(SipTransportProtocol.Tcp, IPAddress.Loopback);
        Assert.Equal("127.0.0.1", contact.Host);
    }

    [Fact]
    public void ABindFailureClosesWhatWasBound()
    {
        using var blocker = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        blocker.Bind(TransportTest.LoopbackAny);
        blocker.Listen();
        int port = ((IPEndPoint)blocker.LocalEndPoint!).Port;
        Assert.ThrowsAny<SocketException>(() => SipTransportManager.Create(TransportTest.Options(TransportTest.Udp(port: port), TransportTest.Tcp(port: port))));

        // The UDP socket bound first was closed, so the port is free again.
        using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        probe.Bind(new IPEndPoint(IPAddress.Loopback, port));
    }

    /// <summary>A minimal manual clock for single-threaded tests.</summary>
    private sealed class ManualClock : TimeProvider
    {
        private long ticks;

        public override long GetTimestamp() => ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public void Advance(TimeSpan by) => ticks += by.Ticks;
    }
}
