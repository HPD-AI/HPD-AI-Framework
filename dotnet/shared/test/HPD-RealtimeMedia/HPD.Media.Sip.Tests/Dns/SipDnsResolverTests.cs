using System.Net;
using System.Net.Sockets;

namespace HPD.Media.Sip.Tests.Dns;

/// <summary>
/// RFC 3263 client procedures against the fake DNS server (design section 13.4).
/// </summary>
public sealed class SipDnsResolverTests
{
    /// <summary>The NAPTR records of RFC 3263 section 4.1's example.</summary>
    private static FakeRecord[] Rfc3263Naptr() =>
    [
        new FakeNaptr("example.com", 300, 50, 50, "s", "SIPS+D2T", "", "_sips._tcp.example.com"),
        new FakeNaptr("example.com", 300, 90, 50, "s", "SIP+D2T", "", "_sip._tcp.example.com"),
        new FakeNaptr("example.com", 300, 100, 50, "s", "SIP+D2U", "", "_sip._udp.example.com"),
    ];

    private static FakeRecord[] Rfc3263Servers() =>
    [
        new FakeSrv("_sips._tcp.example.com", 300, 0, 1, 5061, "server1.example.com"),
        new FakeSrv("_sip._tcp.example.com", 300, 0, 1, 5060, "server1.example.com"),
        new FakeSrv("_sip._tcp.example.com", 300, 0, 2, 5060, "server2.example.com"),
        new FakeSrv("_sip._udp.example.com", 300, 0, 1, 5060, "server1.example.com"),
        new FakeAddress("server1.example.com", 300, IPAddress.Parse("192.0.2.1")),
        new FakeAddress("server2.example.com", 300, IPAddress.Parse("192.0.2.2")),
    ];

    [Fact]
    public async Task Rfc3263Example_ClientWithoutTls_UsesTcpFromNaptrThenSrvThenA()
    {
        await using FakeDnsServer server = FakeDnsServer.Start();
        server.Add(Rfc3263Naptr());
        server.Add(Rfc3263Servers());
        await using SipDnsResolver resolver = DnsTest.Resolver(server);

        IReadOnlyList<SipTarget> targets = await resolver.Resolve("sip:user@example.com", DnsTest.UdpTcp);

        // RFC 3263 4.1: the client supports TCP and UDP, so SIP+D2T (order 90) wins; order 100 (UDP) is a later rule
        // and is not used once order 90 yields targets (RFC 3402 section 3.3).
        Assert.Equal(2, targets.Count);
        Assert.All(targets, t => Assert.Equal(SipTransportProtocol.Tcp, t.Protocol));
        Assert.Equal(
            new[] { "192.0.2.1:5060", "192.0.2.2:5060" }.Order(),
            targets.Select(t => t.EndPoint.ToString()).Order());
        Assert.All(targets, t => Assert.Null(t.TlsHost));
        Assert.All(targets, t => Assert.Equal("example.com", t.Domain));
        Assert.Equal(1, server.Count("example.com", FakeDnsType.Naptr));
        Assert.Equal(1, server.Count("_sip._tcp.example.com", FakeDnsType.Srv));
        Assert.Equal(0, server.Count("_sip._udp.example.com", FakeDnsType.Srv));
        Assert.Equal(1, server.Count("server1.example.com", FakeDnsType.A));
        Assert.Equal(1, server.Count("server1.example.com", FakeDnsType.Aaaa));
    }

    [Fact]
    public async Task Rfc3263Example_ClientWithTls_PrefersSipsAndValidatesAgainstUriDomain()
    {
        await using FakeDnsServer server = FakeDnsServer.Start();
        server.Add(Rfc3263Naptr());
        server.Add(Rfc3263Servers());
        await using SipDnsResolver resolver = DnsTest.Resolver(server);

        IReadOnlyList<SipTarget> targets = await resolver.Resolve("sip:user@example.com", DnsTest.All);

        SipTarget target = Assert.Single(targets);
        Assert.Equal(SipTransportProtocol.Tls, target.Protocol);
        Assert.Equal("192.0.2.1:5061", target.EndPoint.ToString());

        // RFC 5922 section 4: the certificate is checked against the URI's domain, not the SRV target.
        Assert.Equal("example.com", target.TlsHost);
    }

    [Fact]
    public async Task NaptrWithAdditionalRecords_ResolvesFromOneQuery()
    {
        await using FakeDnsServer server = FakeDnsServer.Start();
        server.IncludeAdditionals = true;
        server.Add(Rfc3263Naptr());
        server.Add(Rfc3263Servers());
        await using SipDnsResolver resolver = DnsTest.Resolver(server);

        IReadOnlyList<SipTarget> targets = await resolver.Resolve("sip:example.com", DnsTest.UdpTcp);

        Assert.Equal(2, targets.Count);
        Assert.Single(server.Queries);
        Assert.Equal(FakeDnsType.Naptr, server.Queries.Single().Type);
    }

    [Fact]
    public async Task SipsUri_KeepsOnlySipsNaptrServices()
    {
        await using FakeDnsServer server = FakeDnsServer.Start();
        server.Add(
            new FakeNaptr("example.com", 300, 10, 10, "s", "SIP+D2U", "", "_sip._udp.example.com"),
            new FakeNaptr("example.com", 300, 20, 10, "s", "SIPS+D2T", "", "_sips._tcp.example.com"));
        server.Add(Rfc3263Servers());
        await using SipDnsResolver resolver = DnsTest.Resolver(server);

        IReadOnlyList<SipTarget> targets = await resolver.Resolve("sips:example.com", DnsTest.All);

        SipTarget target = Assert.Single(targets);
        Assert.Equal(SipTransportProtocol.Tls, target.Protocol);
        Assert.Equal(5061, target.EndPoint.Port);
        Assert.Equal(0, server.Count("_sip._udp.example.com", FakeDnsType.Srv));
    }

    [Fact]
    public async Task SipsUri_WithoutTlsAvailable_FailsWithNoUsableTransport()
    {
        await using FakeDnsServer server = FakeDnsServer.Start();
        await using SipDnsResolver resolver = DnsTest.Resolver(server);

        var failure = await Assert.ThrowsAsync<SipResolutionException>(async () => await resolver.Resolve("sips:example.com", DnsTest.UdpTcp));

        Assert.Equal(SipResolutionFailure.NoUsableTransport, failure.Failure);
        Assert.Empty(server.Queries);
    }

    [Fact]
    public async Task NaptrRulesWithOtherFlagsServicesOrRegexp_AreDiscarded()
    {
        await using FakeDnsServer server = FakeDnsServer.Start();
        server.Add(
            new FakeNaptr("example.com", 300, 10, 10, "u", "SIP+D2U", "!^.*$!sip:x@example.net!", "."),
            new FakeNaptr("example.com", 300, 10, 20, "s", "SIP+D2S", "", "_sip._sctp.example.com"),
            new FakeNaptr("example.com", 300, 10, 30, "s", "SIP+D2W", "", "_sip._ws.example.com"),
            new FakeNaptr("example.com", 300, 10, 40, "s", "E2U+sip", "", "_sip._udp.example.com"),
            new FakeNaptr("example.com", 300, 20, 10, "S", "sip+d2u", "", "_sip._udp.example.com"));
        server.Add(Rfc3263Servers());
        await using SipDnsResolver resolver = DnsTest.Resolver(server);

        IReadOnlyList<SipTarget> targets = await resolver.Resolve("sip:example.com", DnsTest.UdpTcp);

        // Flags and services compare without case (RFC 3403 section 4.1).
        SipTarget target = Assert.Single(targets);
        Assert.Equal(SipTransportProtocol.Udp, target.Protocol);
        Assert.Equal("192.0.2.1:5060", target.EndPoint.ToString());
    }

    [Fact]
    public async Task NaptrSameOrder_ExpandsEveryPreferenceInOrder()
    {
        await using FakeDnsServer server = FakeDnsServer.Start();
        server.Add(
            new FakeNaptr("example.com", 300, 10, 20, "s", "SIP+D2T", "", "_sip._tcp.example.com"),
            new FakeNaptr("example.com", 300, 10, 10, "s", "SIP+D2U", "", "_sip._udp.example.com"));
        server.Add(Rfc3263Servers());
        await using SipDnsResolver resolver = DnsTest.Resolver(server, random: new Random(7));

        IReadOnlyList<SipTarget> targets = await resolver.Resolve("sip:example.com", DnsTest.UdpTcp);

        Assert.Equal(SipTransportProtocol.Udp, targets[0].Protocol);
        Assert.Equal(new[] { SipTransportProtocol.Udp, SipTransportProtocol.Tcp, SipTransportProtocol.Tcp }, targets.Select(t => t.Protocol));
    }

    [Fact]
    public async Task NaptrRuleWithoutTargets_FallsToNextOrder()
    {
        await using FakeDnsServer server = FakeDnsServer.Start();
        server.Add(
            new FakeNaptr("example.com", 300, 10, 10, "s", "SIP+D2T", "", "_sip._tcp.missing.example.com"),
            new FakeNaptr("example.com", 300, 20, 10, "s", "SIP+D2U", "", "_sip._udp.example.com"));
        server.Add(Rfc3263Servers());
        await using SipDnsResolver resolver = DnsTest.Resolver(server);

        IReadOnlyList<SipTarget> targets = await resolver.Resolve("sip:example.com", DnsTest.UdpTcp);

        Assert.Equal("Udp:192.0.2.1:5060", Assert.Single(targets).Describe());
    }

    [Fact]
    public async Task NoNaptr_QueriesSrvPerTransportInPreferenceOrder()
    {
        await using FakeDnsServer server = FakeDnsServer.Start();
        server.Add(
            new FakeSrv("_sip._tcp.example.com", 300, 0, 0, 5070, "tcp.example.com"),
            new FakeSrv("_sip._udp.example.com", 300, 0, 0, 5080, "udp.example.com"),
            new FakeAddress("tcp.example.com", 300, IPAddress.Parse("192.0.2.10")),
            new FakeAddress("udp.example.com", 300, IPAddress.Parse("192.0.2.20")));
        await using SipDnsResolver resolver = DnsTest.Resolver(server);

        IReadOnlyList<SipTarget> targets = await resolver.Resolve("sip:example.com", DnsTest.UdpTcp);

        Assert.Equal(new[] { "Udp:192.0.2.20:5080", "Tcp:192.0.2.10:5070" }, targets.Describe());
        Assert.Equal(1, server.Count("example.com", FakeDnsType.Naptr));
    }

    [Fact]
    public async Task NoNaptrForSipUri_QueriesSipsServiceForTls()
    {
        await using FakeDnsServer server = FakeDnsServer.Start();
        server.Add(
            new FakeSrv("_sips._tcp.example.com", 300, 0, 0, 5061, "tls.example.com"),
            new FakeAddress("tls.example.com", 300, IPAddress.Parse("192.0.2.30")));
        await using SipDnsResolver resolver = DnsTest.Resolver(server);

        IReadOnlyList<SipTarget> targets = await resolver.Resolve("sip:example.com", DnsTest.All);

        Assert.Equal("Tls:192.0.2.30:5061", Assert.Single(targets).Describe());
        Assert.Equal(1, server.Count("_sip._udp.example.com", FakeDnsType.Srv));
        Assert.Equal(1, server.Count("_sip._tcp.example.com", FakeDnsType.Srv));
        Assert.Equal(1, server.Count("_sips._tcp.example.com", FakeDnsType.Srv));
    }

    [Fact]
    public async Task NoSrv_UsesAddressRecordsOnDefaultPortWithUdp()
    {
        await using FakeDnsServer server = FakeDnsServer.Start();
        server.Add(
            new FakeAddress("example.com", 300, IPAddress.Parse("192.0.2.40")),
            new FakeAddress("example.com", 300, IPAddress.Parse("2001:db8::40")));
        await using SipDnsResolver resolver = DnsTest.Resolver(server);

        IReadOnlyList<SipTarget> targets = await resolver.Resolve("sip:example.com", DnsTest.UdpTcp);

        // Every address is a target; DNS addresses list IPv4 first.
        Assert.Equal(new[] { "Udp:192.0.2.40:5060", "Udp:[2001:db8::40]:5060" }, targets.Describe());
    }

    [Fact]
    public async Task NoSrv_SipsUsesTlsOnPort5061()
    {
        await using FakeDnsServer server = FakeDnsServer.Start();
        server.Add(new FakeAddress("example.com", 300, IPAddress.Parse("192.0.2.40")));
        await using SipDnsResolver resolver = DnsTest.Resolver(server);

        SipTarget target = Assert.Single(await resolver.Resolve("sips:example.com", DnsTest.All));

        Assert.Equal("Tls:192.0.2.40:5061", target.Describe());
        Assert.Equal("example.com", target.TlsHost);
    }

    [Fact]
    public async Task ExplicitPort_SkipsNaptrAndSrv()
    {
        await using FakeDnsServer server = FakeDnsServer.Start();
        server.Add(Rfc3263Naptr());
        server.Add(Rfc3263Servers());
        server.Add(new FakeAddress("example.com", 300, IPAddress.Parse("192.0.2.50")));
        await using SipDnsResolver resolver = DnsTest.Resolver(server);

        IReadOnlyList<SipTarget> targets = await resolver.Resolve("sip:example.com:5099", DnsTest.UdpTcp);

        Assert.Equal("Udp:192.0.2.50:5099", Assert.Single(targets).Describe());
        Assert.Equal(0, server.Count("example.com", FakeDnsType.Naptr));
        Assert.DoesNotContain(server.Queries, q => q.Type == FakeDnsType.Srv);
    }

    [Fact]
    public async Task ExplicitTransport_QueriesThatSrvOnly()
    {
        await using FakeDnsServer server = FakeDnsServer.Start();
        server.Add(Rfc3263Naptr());
        server.Add(Rfc3263Servers());
        await using SipDnsResolver resolver = DnsTest.Resolver(server);

        IReadOnlyList<SipTarget> targets = await resolver.Resolve("sip:example.com;transport=udp", DnsTest.UdpTcp);

        Assert.Equal("Udp:192.0.2.1:5060", Assert.Single(targets).Describe());
        Assert.Equal(0, server.Count("example.com", FakeDnsType.Naptr));
        Assert.Equal(1, server.Count("_sip._udp.example.com", FakeDnsType.Srv));
    }

    [Fact]
    public async Task SipsWithTransportTcp_MeansTlsAndSipsService()
    {
        await using FakeDnsServer server = FakeDnsServer.Start();
        server.Add(Rfc3263Servers());
        await using SipDnsResolver resolver = DnsTest.Resolver(server);

        SipTarget target = Assert.Single(await resolver.Resolve("sips:example.com;transport=tcp", DnsTest.All));

        Assert.Equal("Tls:192.0.2.1:5061", target.Describe());
        Assert.Equal(1, server.Count("_sips._tcp.example.com", FakeDnsType.Srv));
    }

    [Fact]
    public async Task ExplicitTransportWithoutSrv_FallsBackToAddressRecords()
    {
        await using FakeDnsServer server = FakeDnsServer.Start();
        server.Add(new FakeAddress("example.com", 300, IPAddress.Parse("192.0.2.60")));
        await using SipDnsResolver resolver = DnsTest.Resolver(server);

        SipTarget target = Assert.Single(await resolver.Resolve("sip:example.com;transport=tcp", DnsTest.UdpTcp));

        Assert.Equal("Tcp:192.0.2.60:5060", target.Describe());
    }

    [Theory]
    [InlineData("sip:192.0.2.7", "Udp:192.0.2.7:5060")]
    [InlineData("sip:192.0.2.7:5080", "Udp:192.0.2.7:5080")]
    [InlineData("sip:192.0.2.7;transport=tcp", "Tcp:192.0.2.7:5060")]
    [InlineData("sips:192.0.2.7", "Tls:192.0.2.7:5061")]
    [InlineData("sip:[2001:db8::7]", "Udp:[2001:db8::7]:5060")]
    [InlineData("sip:[2001:db8::7]:5070;transport=TLS", "Tls:[2001:db8::7]:5070")]
    [InlineData("sip:user@example.com;maddr=192.0.2.9", "Udp:192.0.2.9:5060")]
    public async Task NumericHost_IsUsedWithoutDns(string uri, string expected)
    {
        await using FakeDnsServer server = FakeDnsServer.Start();
        await using SipDnsResolver resolver = DnsTest.Resolver(server);

        SipTarget target = Assert.Single(await resolver.Resolve(uri, DnsTest.All));

        Assert.Equal(expected, target.Describe());
        Assert.Empty(server.Queries);
    }

    [Fact]
    public async Task NumericHost_WithOnlyTcpAvailable_UsesTcp()
    {
        await using SipDnsResolver resolver = DnsTest.Resolver([]);

        SipTarget target = Assert.Single(await resolver.Resolve("sip:192.0.2.7", [SipTransportProtocol.Tcp]));

        Assert.Equal("Tcp:192.0.2.7:5060", target.Describe());
    }

    [Theory]
    [InlineData("sips:192.0.2.7;transport=udp", SipResolutionFailure.NoUsableTransport)]
    [InlineData("sip:192.0.2.7;transport=sctp", SipResolutionFailure.NoUsableTransport)]
    [InlineData("sip:192.0.2.7;transport=ws", SipResolutionFailure.NoUsableTransport)]
    [InlineData("sip:192.0.2.7;transport=tls", SipResolutionFailure.NoUsableTransport)]
    [InlineData("tel:+15551234567", SipResolutionFailure.UnsupportedUri)]
    public async Task UnusableUris_FailWithReason(string uri, SipResolutionFailure expected)
    {
        await using SipDnsResolver resolver = DnsTest.Resolver([]);

        var failure = await Assert.ThrowsAsync<SipResolutionException>(async () => await resolver.Resolve(uri, DnsTest.UdpTcp));

        Assert.Equal(expected, failure.Failure);
    }

    [Fact]
    public async Task SecureRequestForSipUri_UsesSipsService()
    {
        await using FakeDnsServer server = FakeDnsServer.Start();
        server.Add(Rfc3263Servers());
        await using SipDnsResolver resolver = DnsTest.Resolver(server);

        SipTarget target = Assert.Single(await resolver.Resolve("sip:example.com;transport=tcp", DnsTest.All, secure: true));

        Assert.Equal("Tls:192.0.2.1:5061", target.Describe());
    }

    [Fact]
    public async Task WeightedSelection_FollowsRfc2782WeightsWithinTwoPercent()
    {
        await using FakeDnsServer server = FakeDnsServer.Start();
        server.Add(
            new FakeSrv("_sip._udp.example.com", 3600, 0, 60, 5060, "a.example.com"),
            new FakeSrv("_sip._udp.example.com", 3600, 0, 30, 5060, "b.example.com"),
            new FakeSrv("_sip._udp.example.com", 3600, 0, 10, 5060, "c.example.com"),
            new FakeAddress("a.example.com", 3600, IPAddress.Parse("192.0.2.1")),
            new FakeAddress("b.example.com", 3600, IPAddress.Parse("192.0.2.2")),
            new FakeAddress("c.example.com", 3600, IPAddress.Parse("192.0.2.3")));
        await using SipDnsResolver resolver = DnsTest.Resolver(server, random: new Random(20261129));

        var first = new Dictionary<string, int>();
        const int Resolutions = 10_000;
        for (int i = 0; i < Resolutions; i++)
        {
            IReadOnlyList<SipTarget> targets = await resolver.Resolve("sip:example.com;transport=udp", DnsTest.UdpTcp);
            Assert.Equal(3, targets.Count);
            string key = targets[0].EndPoint.Address.ToString();
            first[key] = first.GetValueOrDefault(key) + 1;
        }

        Assert.InRange(first["192.0.2.1"] / (double)Resolutions, 0.58, 0.62);
        Assert.InRange(first["192.0.2.2"] / (double)Resolutions, 0.28, 0.32);
        Assert.InRange(first["192.0.2.3"] / (double)Resolutions, 0.08, 0.12);

        // The records were cached: one SRV query in total.
        Assert.Equal(1, server.Count("_sip._udp.example.com", FakeDnsType.Srv));
    }

    [Fact]
    public async Task ZeroWeights_AreSelectedAfterWeightedOnesRarely()
    {
        // RFC 2782: zero-weight records go first in the selection pool and are picked only when the random number is 0.
        await using SipDnsResolver resolver = DnsTest.Resolver([], random: new Random(1));
        List<SipDnsSrvRecord> records =
        [
            new("_sip._udp.example.com", 60, 0, 100, 5060, "heavy.example.com"),
            new("_sip._udp.example.com", 60, 0, 0, 5060, "zero.example.com"),
        ];

        int zeroFirst = 0;
        for (int i = 0; i < 10_000; i++)
        {
            if (resolver.OrderSrvRecords(records)[0].Target == "zero.example.com")
            {
                zeroFirst++;
            }
        }

        Assert.InRange(zeroFirst, 50, 200);
    }

    [Fact]
    public async Task Priorities_AreTriedLowestFirstAndEveryTargetIsListedForFailover()
    {
        await using FakeDnsServer server = FakeDnsServer.Start();
        server.Add(
            new FakeSrv("_sip._udp.example.com", 300, 20, 0, 5060, "backup.example.com"),
            new FakeSrv("_sip._udp.example.com", 300, 10, 50, 5060, "primary1.example.com"),
            new FakeSrv("_sip._udp.example.com", 300, 10, 50, 5060, "primary2.example.com"),
            new FakeAddress("backup.example.com", 300, IPAddress.Parse("192.0.2.99")),
            new FakeAddress("primary1.example.com", 300, IPAddress.Parse("192.0.2.11")),
            new FakeAddress("primary1.example.com", 300, IPAddress.Parse("2001:db8::11")),
            new FakeAddress("primary2.example.com", 300, IPAddress.Parse("192.0.2.12")));
        await using SipDnsResolver resolver = DnsTest.Resolver(server, random: new Random(3));

        for (int i = 0; i < 50; i++)
        {
            IReadOnlyList<SipTarget> targets = await resolver.Resolve("sip:example.com;transport=udp", DnsTest.UdpTcp);

            Assert.Equal(4, targets.Count);
            Assert.Equal("192.0.2.99", targets[^1].EndPoint.Address.ToString());
            Assert.Equal(
                new[] { "192.0.2.11", "192.0.2.12", "2001:db8::11" },
                targets.Take(3).Select(t => t.EndPoint.Address.ToString()).Order());

            // A target's addresses stay together, IPv4 first.
            int v4 = targets.ToList().FindIndex(t => t.EndPoint.Address.ToString() == "192.0.2.11");
            Assert.Equal("2001:db8::11", targets[v4 + 1].EndPoint.Address.ToString());
        }
    }

    [Fact]
    public async Task SingleSrvWithRootTarget_MeansNotOffered_WithoutAddressFallback()
    {
        await using FakeDnsServer server = FakeDnsServer.Start();
        server.Add(
            new FakeSrv("_sip._udp.example.com", 300, 0, 0, 0, "."),
            new FakeAddress("example.com", 300, IPAddress.Parse("192.0.2.70")));
        await using SipDnsResolver resolver = DnsTest.Resolver(server);

        var failure = await Assert.ThrowsAsync<SipResolutionException>(async () => await resolver.Resolve("sip:example.com;transport=udp"));

        Assert.Equal(SipResolutionFailure.NotFound, failure.Failure);
        Assert.Equal(0, server.Count("example.com", FakeDnsType.A));
    }

    [Fact]
    public async Task SrvTargetBehindCname_IsFollowed()
    {
        await using FakeDnsServer server = FakeDnsServer.Start();
        server.Add(
            new FakeSrv("_sip._udp.example.com", 300, 0, 0, 5060, "alias.example.com"),
            new FakeCname("alias.example.com", 120, "alias2.example.net"),
            new FakeCname("alias2.example.net", 120, "real.example.net"),
            new FakeAddress("real.example.net", 300, IPAddress.Parse("192.0.2.80")));
        await using SipDnsResolver resolver = DnsTest.Resolver(server);

        SipTarget target = Assert.Single(await resolver.Resolve("sip:example.com;transport=udp"));

        Assert.Equal("Udp:192.0.2.80:5060", target.Describe());
    }

    [Fact]
    public async Task CnameChainAcrossQueries_IsFollowed()
    {
        await using FakeDnsServer server = FakeDnsServer.Start();
        server.Add(
            new FakeCname("alias.example.com", 120, "real.example.org"),
            new FakeAddress("real.example.org", 300, IPAddress.Parse("192.0.2.81")));

        // The server answers alias.example.com with only the CNAME, like an authoritative server for one zone.
        server.Behavior = q => q.Name == "alias.example.com" && q.Type == FakeDnsType.A
            ? new FakeDnsAction(FakeDnsWire.Response(q, answers: [new FakeCname("alias.example.com", 120, "real.example.org")]))
            : null;
        await using SipDnsResolver resolver = DnsTest.Resolver(server);

        SipTarget target = Assert.Single(await resolver.Resolve("sip:alias.example.com:5060"));

        Assert.Equal("Udp:192.0.2.81:5060", target.Describe());
        Assert.Equal(1, server.Count("real.example.org", FakeDnsType.A));
    }

    [Fact]
    public async Task CnameLoop_FailsResolution()
    {
        await using FakeDnsServer server = FakeDnsServer.Start();
        server.Add(
            new FakeCname("loop1.example.com", 120, "loop2.example.com"),
            new FakeCname("loop2.example.com", 120, "loop1.example.com"));
        await using SipDnsResolver resolver = DnsTest.Resolver(server);

        var failure = await Assert.ThrowsAsync<SipResolutionException>(async () => await resolver.Resolve("sip:loop1.example.com:5060"));

        Assert.Equal(SipResolutionFailure.ServerFailure, failure.Failure);
    }

    [Fact]
    public async Task Ttl_ExpiresOnTheClock()
    {
        var clock = new SteppedClock();
        await using FakeDnsServer server = FakeDnsServer.Start();
        server.Add(
            new FakeSrv("_sip._udp.example.com", 30, 0, 0, 5060, "a.example.com"),
            new FakeAddress("a.example.com", 300, IPAddress.Parse("192.0.2.1")));
        await using SipDnsResolver resolver = DnsTest.Resolver(server, time: clock);

        await resolver.Resolve("sip:example.com;transport=udp");
        clock.Advance(TimeSpan.FromSeconds(29));
        await resolver.Resolve("sip:example.com;transport=udp");
        Assert.Equal(1, server.Count("_sip._udp.example.com", FakeDnsType.Srv));
        Assert.Equal(1, server.Count("a.example.com", FakeDnsType.A));

        clock.Advance(TimeSpan.FromSeconds(2));
        await resolver.Resolve("sip:example.com;transport=udp");
        Assert.Equal(2, server.Count("_sip._udp.example.com", FakeDnsType.Srv));
        Assert.Equal(1, server.Count("a.example.com", FakeDnsType.A));
    }

    [Fact]
    public async Task Ttl_IsCappedByMaxTtl()
    {
        var clock = new SteppedClock();
        await using FakeDnsServer server = FakeDnsServer.Start();
        server.Add(new FakeAddress("example.com", 86400, IPAddress.Parse("192.0.2.1")));
        await using SipDnsResolver resolver = DnsTest.Resolver([server.EndPoint], time: clock, maxTtl: TimeSpan.FromSeconds(10));

        await resolver.Resolve("sip:example.com:5060");
        clock.Advance(TimeSpan.FromSeconds(11));
        await resolver.Resolve("sip:example.com:5060");

        Assert.Equal(2, server.Count("example.com", FakeDnsType.A));
    }

    [Fact]
    public async Task NegativeAnswers_AreCachedForSoaMinimum()
    {
        var clock = new SteppedClock();
        await using FakeDnsServer server = FakeDnsServer.Start();
        server.NegativeTtl = 20;
        server.Add(new FakeAddress("example.com", 300, IPAddress.Parse("192.0.2.1")));
        await using SipDnsResolver resolver = DnsTest.Resolver(server, time: clock);

        await resolver.Resolve("sip:example.com");
        await resolver.Resolve("sip:example.com");
        Assert.Equal(1, server.Count("example.com", FakeDnsType.Naptr));
        Assert.Equal(1, server.Count("_sip._udp.example.com", FakeDnsType.Srv));

        clock.Advance(TimeSpan.FromSeconds(21));
        await resolver.Resolve("sip:example.com");
        Assert.Equal(2, server.Count("example.com", FakeDnsType.Naptr));
    }

    [Fact]
    public async Task NegativeTtl_IsCappedByMaxNegativeTtl()
    {
        var clock = new SteppedClock();
        await using FakeDnsServer server = FakeDnsServer.Start();
        server.NegativeTtl = 86400;
        server.Add(new FakeAddress("example.com", 300, IPAddress.Parse("192.0.2.1")));
        await using SipDnsResolver resolver = DnsTest.Resolver(server, time: clock, maxNegativeTtl: TimeSpan.FromSeconds(5));

        await resolver.Resolve("sip:example.com");
        clock.Advance(TimeSpan.FromSeconds(6));
        await resolver.Resolve("sip:example.com");

        Assert.Equal(2, server.Count("example.com", FakeDnsType.Naptr));
    }

    [Fact]
    public async Task NegativeAnswersWithoutSoa_AreNotCached()
    {
        await using FakeDnsServer server = FakeDnsServer.Start();
        server.IncludeSoa = false;
        server.Add(new FakeAddress("example.com", 300, IPAddress.Parse("192.0.2.1")));
        await using SipDnsResolver resolver = DnsTest.Resolver(server);

        await resolver.Resolve("sip:example.com");
        await resolver.Resolve("sip:example.com");

        Assert.Equal(2, server.Count("example.com", FakeDnsType.Naptr));
    }

    [Fact]
    public async Task NonexistentDomain_FailsWithNotFound()
    {
        await using FakeDnsServer server = FakeDnsServer.Start();
        await using SipDnsResolver resolver = DnsTest.Resolver(server);

        var failure = await Assert.ThrowsAsync<SipResolutionException>(async () => await resolver.Resolve("sip:nowhere.example.com"));

        Assert.Equal(SipResolutionFailure.NotFound, failure.Failure);
        Assert.Equal("nowhere.example.com", failure.Host);
    }

    [Fact]
    public async Task ConcurrentIdenticalQueries_AreCoalesced()
    {
        await using FakeDnsServer server = FakeDnsServer.Start();
        server.Add(
            new FakeSrv("_sip._udp.example.com", 300, 0, 0, 5060, "a.example.com"),
            new FakeAddress("a.example.com", 300, IPAddress.Parse("192.0.2.1")));
        server.Behavior = q => q.Type == FakeDnsType.Srv ? new FakeDnsAction(Delay: TimeSpan.FromMilliseconds(200)) : null;
        await using SipDnsResolver resolver = DnsTest.Resolver(server);

        Task<IReadOnlyList<SipTarget>>[] resolutions = [.. Enumerable.Range(0, 8).Select(_ => resolver.Resolve("sip:example.com;transport=udp").AsTask())];
        IReadOnlyList<SipTarget>[] results = await Task.WhenAll(resolutions);

        Assert.All(results, r => Assert.Equal("Udp:192.0.2.1:5060", Assert.Single(r).Describe()));
        Assert.Equal(1, server.Count("_sip._udp.example.com", FakeDnsType.Srv));
        Assert.True(resolver.CoalescedLookups >= 7, $"{resolver.CoalescedLookups} lookups joined a query in flight.");
    }

    [Fact]
    public async Task CancelledCaller_DoesNotFailOthersSharingTheQuery()
    {
        await using FakeDnsServer server = FakeDnsServer.Start();
        server.Add(new FakeAddress("example.com", 300, IPAddress.Parse("192.0.2.1")));
        server.Behavior = q => new FakeDnsAction(Delay: TimeSpan.FromMilliseconds(150));
        await using SipDnsResolver resolver = DnsTest.Resolver(server);

        using var cancel = new CancellationTokenSource();
        ValueTask<IReadOnlyList<SipTarget>> cancelled = resolver.ResolveAsync(SipUri.Parse("sip:example.com:5060"), new SipResolveRequest(DnsTest.UdpTcp, false), cancel.Token);
        ValueTask<IReadOnlyList<SipTarget>> other = resolver.Resolve("sip:example.com:5060");
        cancel.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await cancelled);
        Assert.Equal("Udp:192.0.2.1:5060", Assert.Single(await other).Describe());
    }

    [Fact]
    public async Task FailedTargets_AreDemotedThenRestored()
    {
        var clock = new SteppedClock();
        await using FakeDnsServer server = FakeDnsServer.Start();
        server.Add(
            new FakeSrv("_sip._udp.example.com", 3600, 10, 0, 5060, "a.example.com"),
            new FakeSrv("_sip._udp.example.com", 3600, 20, 0, 5060, "b.example.com"),
            new FakeSrv("_sip._udp.example.com", 3600, 30, 0, 5060, "c.example.com"),
            new FakeAddress("a.example.com", 3600, IPAddress.Parse("192.0.2.1")),
            new FakeAddress("b.example.com", 3600, IPAddress.Parse("192.0.2.2")),
            new FakeAddress("c.example.com", 3600, IPAddress.Parse("192.0.2.3")));
        await using SipDnsResolver resolver = DnsTest.Resolver(server, time: clock);

        IReadOnlyList<SipTarget> before = await resolver.Resolve("sip:example.com;transport=udp");
        Assert.Equal(new[] { "Udp:192.0.2.1:5060", "Udp:192.0.2.2:5060", "Udp:192.0.2.3:5060" }, before.Describe());

        resolver.ReportFailure(before[0], retryAfter: null);
        IReadOnlyList<SipTarget> demoted = await resolver.Resolve("sip:example.com;transport=udp");
        Assert.Equal(new[] { "Udp:192.0.2.2:5060", "Udp:192.0.2.3:5060", "Udp:192.0.2.1:5060" }, demoted.Describe());

        clock.Advance(TimeSpan.FromSeconds(31));
        IReadOnlyList<SipTarget> restored = await resolver.Resolve("sip:example.com;transport=udp");
        Assert.Equal(before.Describe(), restored.Describe());
    }

    [Fact]
    public async Task RetryAfter_ExtendsDemotion()
    {
        var clock = new SteppedClock();
        await using FakeDnsServer server = FakeDnsServer.Start();
        server.Add(
            new FakeSrv("_sip._udp.example.com", 3600, 10, 0, 5060, "a.example.com"),
            new FakeSrv("_sip._udp.example.com", 3600, 20, 0, 5060, "b.example.com"),
            new FakeAddress("a.example.com", 3600, IPAddress.Parse("192.0.2.1")),
            new FakeAddress("b.example.com", 3600, IPAddress.Parse("192.0.2.2")));
        await using SipDnsResolver resolver = DnsTest.Resolver(server, time: clock);

        IReadOnlyList<SipTarget> before = await resolver.Resolve("sip:example.com;transport=udp");
        resolver.ReportFailure(before[0], retryAfter: TimeSpan.FromSeconds(120));

        clock.Advance(TimeSpan.FromSeconds(60));
        Assert.Equal("Udp:192.0.2.2:5060", (await resolver.Resolve("sip:example.com;transport=udp"))[0].Describe());
        clock.Advance(TimeSpan.FromSeconds(61));
        Assert.Equal("Udp:192.0.2.1:5060", (await resolver.Resolve("sip:example.com;transport=udp"))[0].Describe());
    }

    [Fact]
    public async Task OperatingSystemLookup_ResolvesSrvTargetsByDefault()
    {
        await using FakeDnsServer server = FakeDnsServer.Start();
        server.Add(new FakeSrv("_sip._udp.example.com", 300, 0, 0, 5062, "pbx.example.com"));
        var asked = new List<string>();
        Task<IPAddress[]> OperatingSystem(string host, CancellationToken token)
        {
            lock (asked)
            {
                asked.Add(host);
            }

            return Task.FromResult(new[] { IPAddress.Parse("2001:db8::5"), IPAddress.Parse("192.0.2.5") });
        }

        await using SipDnsResolver resolver = DnsTest.Resolver(server, operatingSystem: OperatingSystem, operatingSystemAddresses: true);

        IReadOnlyList<SipTarget> targets = await resolver.Resolve("sip:example.com;transport=udp");

        // The operating system's order (RFC 6724) is kept.
        Assert.Equal(new[] { "Udp:[2001:db8::5]:5062", "Udp:192.0.2.5:5062" }, targets.Describe());
        Assert.Equal(new[] { "pbx.example.com" }, asked);
        Assert.DoesNotContain(server.Queries, q => q.Type is FakeDnsType.A or FakeDnsType.Aaaa);
    }

    [Fact]
    public async Task OperatingSystemLookup_IsCachedForItsTtl()
    {
        var clock = new SteppedClock();
        int calls = 0;
        Task<IPAddress[]> OperatingSystem(string host, CancellationToken token)
        {
            Interlocked.Increment(ref calls);
            return Task.FromResult(new[] { IPAddress.Parse("192.0.2.5") });
        }

        await using SipDnsResolver resolver = DnsTest.Resolver([], time: clock, operatingSystem: OperatingSystem, operatingSystemAddresses: true);

        await resolver.Resolve("sip:pbx.example.com:5060");
        clock.Advance(TimeSpan.FromSeconds(59));
        await resolver.Resolve("sip:pbx.example.com:5060");
        Assert.Equal(1, calls);
        clock.Advance(TimeSpan.FromSeconds(2));
        await resolver.Resolve("sip:pbx.example.com:5060");
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task OperatingSystemHostNotFound_FailsWithNotFound()
    {
        static Task<IPAddress[]> OperatingSystem(string host, CancellationToken token) => throw new SocketException((int)SocketError.HostNotFound);
        await using SipDnsResolver resolver = DnsTest.Resolver([], operatingSystem: OperatingSystem, operatingSystemAddresses: true);

        var failure = await Assert.ThrowsAsync<SipResolutionException>(async () => await resolver.Resolve("sip:missing.example.com:5060"));

        Assert.Equal(SipResolutionFailure.NotFound, failure.Failure);
    }

    [Fact]
    public async Task SingleLabelAndLocalNames_GoToTheOperatingSystemOnly()
    {
        await using FakeDnsServer server = FakeDnsServer.Start();
        Task<IPAddress[]> OperatingSystem(string host, CancellationToken token) => Task.FromResult(new[] { IPAddress.Parse("10.0.0.5") });
        await using SipDnsResolver resolver = DnsTest.Resolver(server, operatingSystem: OperatingSystem);

        Assert.Equal("Udp:10.0.0.5:5060", Assert.Single(await resolver.Resolve("sip:pbx")).Describe());
        Assert.Equal("Udp:10.0.0.5:5060", Assert.Single(await resolver.Resolve("sip:phone.local")).Describe());
        Assert.Empty(server.Queries);
    }

    [Fact]
    public async Task EmptyNameServerList_SkipsNaptrAndSrv()
    {
        Task<IPAddress[]> OperatingSystem(string host, CancellationToken token) => Task.FromResult(new[] { IPAddress.Parse("192.0.2.5") });
        await using SipDnsResolver resolver = DnsTest.Resolver([], operatingSystem: OperatingSystem, operatingSystemAddresses: false);

        SipTarget target = Assert.Single(await resolver.Resolve("sip:example.com"));

        Assert.Equal("Udp:192.0.2.5:5060", target.Describe());
    }

    [Fact]
    public async Task RealOperatingSystemLookup_ResolvesLocalhost()
    {
        await using var resolver = new SipDnsResolver(new SipDnsResolverOptions { NameServers = [] });

        IReadOnlyList<SipTarget> targets = await resolver.Resolve("sip:localhost");

        Assert.NotEmpty(targets);
        Assert.All(targets, t => Assert.True(IPAddress.IsLoopback(t.EndPoint.Address)));
        Assert.All(targets, t => Assert.Equal(5060, t.EndPoint.Port));
    }

    [Fact]
    public async Task SilentServers_FallBackToAddressRecordsThroughTheOperatingSystem()
    {
        await using FakeDnsServer server = FakeDnsServer.Start();
        server.Behavior = _ => new FakeDnsAction(Drop: true);
        Task<IPAddress[]> OperatingSystem(string host, CancellationToken token) => Task.FromResult(new[] { IPAddress.Parse("192.0.2.5") });
        await using SipDnsResolver resolver = DnsTest.Resolver([server.EndPoint], operatingSystem: OperatingSystem, operatingSystemAddresses: true, queryTimeout: TimeSpan.FromMilliseconds(100), attempts: 1);

        // NAPTR and SRV time out; like pjsip (pjutil/srv_resolver.c:831-870) the domain's addresses are used.
        SipTarget target = Assert.Single(await resolver.Resolve("sip:example.com"));

        Assert.Equal("Udp:192.0.2.5:5060", target.Describe());
    }

    [Fact]
    public async Task SilentServersForAddresses_FailWithTimeout()
    {
        await using FakeDnsServer server = FakeDnsServer.Start();
        server.Behavior = _ => new FakeDnsAction(Drop: true);
        await using SipDnsResolver resolver = DnsTest.Resolver([server.EndPoint], queryTimeout: TimeSpan.FromMilliseconds(100), attempts: 1);

        var failure = await Assert.ThrowsAsync<SipResolutionException>(async () => await resolver.Resolve("sip:example.com:5060"));

        Assert.Equal(SipResolutionFailure.Timeout, failure.Failure);
    }

    [Fact]
    public async Task MalformedResponses_FailResolutionWithoutThrowingAnythingElse()
    {
        await using FakeDnsServer server = FakeDnsServer.Start();
        var random = new Random(42);
        server.Behavior = q =>
        {
            byte[] garbage = new byte[random.Next(0, 80)];
            random.NextBytes(garbage);
            if (garbage.Length >= 2)
            {
                garbage[0] = (byte)(q.Id >> 8);
                garbage[1] = (byte)q.Id;
            }

            return new FakeDnsAction(garbage);
        };
        await using SipDnsResolver resolver = DnsTest.Resolver([server.EndPoint], queryTimeout: TimeSpan.FromMilliseconds(100), attempts: 1);

        var failure = await Assert.ThrowsAsync<SipResolutionException>(async () => await resolver.Resolve("sip:example.com:5060"));

        Assert.Equal(SipResolutionFailure.Timeout, failure.Failure);
    }

    [Fact]
    public async Task PointerLoopInAnswer_IsRejectedAndTheNextServerAnswers()
    {
        await using FakeDnsServer bad = FakeDnsServer.Start();
        await using FakeDnsServer good = FakeDnsServer.Start();
        good.Add(new FakeAddress("example.com", 300, IPAddress.Parse("192.0.2.1")));
        bad.Behavior = q =>
        {
            byte[] reply = FakeDnsWire.Response(q, answers: [new FakeAddress("example.com", 300, IPAddress.Parse("198.51.100.1"))], compress: false);

            // Replace the answer's owner name with a pointer to itself.
            int answerOffset = 12 + FakeDnsWire.EncodeName(q.Name).Length + 4;
            byte[] looped = [.. reply[..answerOffset], (byte)(0xC0 | (answerOffset >> 8)), (byte)answerOffset, .. reply[(answerOffset + FakeDnsWire.EncodeName("example.com").Length)..]];
            return new FakeDnsAction(looped);
        };
        await using SipDnsResolver resolver = DnsTest.Resolver([bad.EndPoint, good.EndPoint], queryTimeout: TimeSpan.FromMilliseconds(150), attempts: 1);

        SipTarget target = Assert.Single(await resolver.Resolve("sip:example.com:5060"));

        Assert.Equal("Udp:192.0.2.1:5060", target.Describe());
    }

    [Fact]
    public async Task ResolveAfterDispose_Throws()
    {
        var resolver = DnsTest.Resolver([]);
        await resolver.DisposeAsync();

        await Assert.ThrowsAsync<ObjectDisposedException>(async () => await resolver.Resolve("sip:192.0.2.1"));
    }

    [Fact]
    public void Options_AreValidatedUpFront()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new SipDnsResolver(new SipDnsResolverOptions { QueryTimeout = TimeSpan.Zero }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SipDnsResolver(new SipDnsResolverOptions { AttemptsPerServer = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SipDnsResolver(new SipDnsResolverOptions { AttemptsPerServer = 11 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SipDnsResolver(new SipDnsResolverOptions { MaxTtl = TimeSpan.FromSeconds(-1) }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SipDnsResolver(new SipDnsResolverOptions { MaxCacheEntries = 0 }));
        Assert.Throws<ArgumentException>(() => new SipDnsResolver(new SipDnsResolverOptions { TransportPreference = [] }));
        Assert.Throws<ArgumentException>(() => new SipDnsResolver(new SipDnsResolverOptions { TransportPreference = [SipTransportProtocol.Udp, SipTransportProtocol.Udp] }));
        Assert.Throws<ArgumentException>(() => new SipDnsResolver(new SipDnsResolverOptions { TransportPreference = [(SipTransportProtocol)9] }));
        Assert.Throws<ArgumentException>(() => new SipDnsResolver(new SipDnsResolverOptions { NameServers = [null!] }));
    }

    [Fact]
    public async Task NameServerWithPortZero_UsesPort53()
    {
        await using var resolver = new SipDnsResolver(new SipDnsResolverOptions { NameServers = [new IPEndPoint(IPAddress.Loopback, 0)] });

        Assert.Equal(new IPEndPoint(IPAddress.Loopback, 53), Assert.Single(resolver.NameServers.Current));
    }
}
