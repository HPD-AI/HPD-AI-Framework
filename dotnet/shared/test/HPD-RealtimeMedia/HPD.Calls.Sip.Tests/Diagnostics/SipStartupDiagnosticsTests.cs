#nullable enable

using System.Net;
using HPD.Calls;
using HPD.Calls.Sip.Tests.Endpoint;
using HPD.Media.Sip;
using HPD.Media.Transport;
using Microsoft.Extensions.Logging;
using static HPD.Calls.Sip.Tests.Endpoint.EndpointKit;

namespace HPD.Calls.Sip.Tests.Diagnostics;

/// <summary>
/// T-S8 design 7.3: the start summary and the configuration warnings, each firing on its condition and only then. The checks
/// read configuration only, so most tests run them on an endpoint that was never started.
/// </summary>
public sealed class SipStartupDiagnosticsTests
{
    private const int NoPublicAddress = 3050;
    private const int PrivateAdvertisedAddress = 3051;
    private const int OpenToAnyCaller = 3052;
    private const int NoMediaPortRange = 3053;
    private const int TrunkTransportNotListening = 3054;

    private static readonly SipTrunk PublicTrunk = new() { Name = "twilio", Outbound = new SipOutboundTrunk { Address = "acme.pstn.twilio.com", Numbers = ["+15551110000"] } };
    private static readonly SipTrunk PrivateTrunk = new() { Name = "asterisk", Outbound = new SipOutboundTrunk { Address = "10.0.0.5", Numbers = ["+15551110000"] } };
    private static readonly SipListenerOptions WildcardUdp = new() { Protocol = SipTransportProtocol.Udp, EndPoint = new IPEndPoint(IPAddress.Any, 5060) };
    private static readonly SipCallOptions FixedMedia = SipMediaDefaults with { BindAddress = IPAddress.Any, Ports = new UdpPortRange(40000, 40100), AdvertisedAddress = IPAddress.Parse("203.0.113.7") };

    // ---- SipNoPublicAddress ----

    [Fact]
    public async Task NoPublicAddress_FiresForAWildcardListenerAndWildcardMedia_WhenATrunkIsPublic()
    {
        CapturingLoggerFactory logs = await CheckAsync(o => o with
        {
            Listeners = [WildcardUdp],
            Calls = SipMediaDefaults with { BindAddress = IPAddress.Any, Ports = new UdpPortRange(40000, 40100) },
            Trunks = [PublicTrunk]
        });

        IReadOnlyList<CapturedLog> warnings = logs.WithId(NoPublicAddress);
        Assert.Equal(2, warnings.Count);
        Assert.All(warnings, warning => Assert.Equal(LogLevel.Warning, warning.Level));
        Assert.All(warnings, warning => Assert.Equal("twilio", warning["Trunk"]));
        Assert.Contains(warnings, warning => ((string)warning["Where"]!).Contains("Udp listener", StringComparison.Ordinal));
        Assert.Contains(warnings, warning => ((string)warning["Where"]!).Contains("media bind address", StringComparison.Ordinal));
        Assert.Contains("PublicAddress", warnings[0].Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NoPublicAddress_FiresForPublicAllowedSources()
    {
        var inbound = new SipTrunk { Name = "provider", Inbound = new SipInboundTrunk { AllowedSources = [SipAddressRange.Parse("54.172.60.0/30")] } };
        CapturingLoggerFactory logs = await CheckAsync(o => o with { Listeners = [WildcardUdp], Calls = FixedMedia, Trunks = [inbound] });

        CapturedLog warning = Assert.Single(logs.WithId(NoPublicAddress));
        Assert.Equal("provider", warning["Trunk"]);
    }

    [Fact]
    public async Task NoPublicAddress_DoesNotFire_WithAPublicAddress_PrivateTrunks_OrPublicBinds()
    {
        CapturingLoggerFactory withPublicAddress = await CheckAsync(o => o with
        {
            Listeners = [WildcardUdp],
            Calls = SipMediaDefaults with { BindAddress = IPAddress.Any, Ports = new UdpPortRange(40000, 40100) },
            Trunks = [PublicTrunk],
            PublicAddress = "203.0.113.7"
        });
        Assert.Empty(withPublicAddress.WithId(NoPublicAddress));

        CapturingLoggerFactory privateTrunk = await CheckAsync(o => o with
        {
            Listeners = [WildcardUdp],
            Calls = SipMediaDefaults with { BindAddress = IPAddress.Any, Ports = new UdpPortRange(40000, 40100) },
            Trunks = [PrivateTrunk, new SipTrunk { Name = "lan", Outbound = new SipOutboundTrunk { Address = "asterisk:5060" } }]
        });
        Assert.Empty(privateTrunk.WithId(NoPublicAddress));

        CapturingLoggerFactory explicitValues = await CheckAsync(o => o with
        {
            Listeners = [WildcardUdp with { PublicHost = "sip.example.com" }],
            Calls = FixedMedia,
            Trunks = [PublicTrunk]
        });
        Assert.Empty(explicitValues.WithId(NoPublicAddress));
    }

    // ---- SipPrivateAdvertisedAddress ----

    [Theory]
    [InlineData("10.1.2.3")]
    [InlineData("172.20.0.4")]
    [InlineData("192.168.1.20")]
    [InlineData("100.64.0.9")]
    [InlineData("169.254.10.1")]
    public async Task PrivateAdvertisedAddress_FiresForRfc1918CgnatAndLinkLocal_WhenATrunkIsPublic(string advertised)
    {
        CapturingLoggerFactory logs = await CheckAsync(o => o with
        {
            Listeners = [Listener(SipTransportProtocol.Udp) with { PublicHost = "203.0.113.7" }],
            Calls = FixedMedia with { AdvertisedAddress = IPAddress.Parse(advertised) },
            Trunks = [PublicTrunk]
        });

        CapturedLog warning = Assert.Single(logs.WithId(PrivateAdvertisedAddress));
        Assert.Equal(IPAddress.Parse(advertised), warning["AdvertisedAddress"]);
        Assert.Equal("Calls", warning["Owner"]);
    }

    [Fact]
    public async Task PrivateAdvertisedAddress_DoesNotFire_ForAPublicAddress_OrPrivateTrunks()
    {
        CapturingLoggerFactory publicAddress = await CheckAsync(o => o with { Calls = FixedMedia, Trunks = [PublicTrunk] });
        Assert.Empty(publicAddress.WithId(PrivateAdvertisedAddress));

        CapturingLoggerFactory privateTrunk = await CheckAsync(o => o with { Calls = FixedMedia with { AdvertisedAddress = IPAddress.Parse("10.1.2.3") }, Trunks = [PrivateTrunk] });
        Assert.Empty(privateTrunk.WithId(PrivateAdvertisedAddress));
    }

    [Fact]
    public async Task PrivateAdvertisedAddress_ChecksATrunksOwnMedia()
    {
        SipTrunk trunk = PublicTrunk with { Media = FixedMedia with { AdvertisedAddress = IPAddress.Parse("192.168.0.4") } };
        CapturingLoggerFactory logs = await CheckAsync(o => o with { Calls = FixedMedia, Trunks = [trunk] });

        CapturedLog warning = Assert.Single(logs.WithId(PrivateAdvertisedAddress));
        Assert.Equal("trunk twilio", warning["Owner"]);
    }

    // ---- SipOpenToAnyCaller ----

    [Fact]
    public async Task OpenToAnyCaller_FiresForANonLoopbackListener()
    {
        CapturingLoggerFactory logs = await CheckAsync(o => o with
        {
            Listeners = [WildcardUdp, Listener(SipTransportProtocol.Udp)],
            Calls = FixedMedia,
            AcceptCallsWithoutTrunk = true
        });

        CapturedLog warning = Assert.Single(logs.WithId(OpenToAnyCaller));
        Assert.Equal(WildcardUdp.EndPoint, warning["EndPoint"]);
        Assert.Contains("Anyone who reaches the port can call", warning.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OpenToAnyCaller_DoesNotFire_OnLoopback_OrWithoutTheOption()
    {
        CapturingLoggerFactory loopback = await CheckAsync(o => o with { Calls = FixedMedia, AcceptCallsWithoutTrunk = true });
        Assert.Empty(loopback.WithId(OpenToAnyCaller));

        CapturingLoggerFactory off = await CheckAsync(o => o with { Listeners = [WildcardUdp], Calls = FixedMedia });
        Assert.Empty(off.WithId(OpenToAnyCaller));
    }

    // ---- SipNoMediaPortRange ----

    [Fact]
    public async Task NoMediaPortRange_FiresForWildcardMediaWithoutPorts_OfTheEndpointAndOfATrunk()
    {
        SipTrunk trunk = PrivateTrunk with { Media = new SipCallOptions { BindAddress = IPAddress.Any } };
        CapturingLoggerFactory logs = await CheckAsync(o => o with
        {
            Calls = SipMediaDefaults with { BindAddress = IPAddress.Any, Ports = null },
            Trunks = [trunk, PrivateTrunk with { Name = "other" }]
        });

        Assert.Equal(["Calls", "trunk asterisk"], logs.WithId(NoMediaPortRange).Select(warning => (string)warning["Owner"]!));
    }

    [Fact]
    public async Task NoMediaPortRange_DoesNotFire_WithPorts_OrASpecificBind()
    {
        CapturingLoggerFactory ports = await CheckAsync(o => o with { Calls = SipMediaDefaults with { BindAddress = IPAddress.Any, Ports = new UdpPortRange(40000, 40100) } });
        Assert.Empty(ports.WithId(NoMediaPortRange));

        CapturingLoggerFactory bound = await CheckAsync(o => o with { Calls = SipMediaDefaults with { BindAddress = IPAddress.Loopback, Ports = null } });
        Assert.Empty(bound.WithId(NoMediaPortRange));
    }

    [Fact]
    public async Task NoMediaPortRange_IgnoresTheEndpointsMedia_WhenEveryTrunkHasItsOwn()
    {
        SipTrunk trunk = PrivateTrunk with { Media = FixedMedia };
        CapturingLoggerFactory logs = await CheckAsync(o => o with { Calls = SipMediaDefaults with { BindAddress = IPAddress.Any, Ports = null }, Trunks = [trunk] });
        Assert.Empty(logs.WithId(NoMediaPortRange));
    }

    // ---- SipTrunkTransportNotListening ----

    [Fact]
    public async Task TrunkTransportNotListening_FiresForATlsOrTcpTrunkOnAUdpOnlyEndpoint()
    {
        var registration = new SipTrunk
        {
            Name = "pbx",
            Registration = new SipTrunkRegistration
            {
                Registrar = SipUri.Parse("sips:pbx.example.com"),
                AddressOfRecord = HPD.Media.Sip.SipNameAddress.Parse("<sips:1001@pbx.example.com>"),
                Credentials = Credentials("1001", "secret")
            }
        };
        CapturingLoggerFactory logs = await CheckAsync(o => o with
        {
            Calls = FixedMedia,
            Trunks = [PrivateTrunk with { Outbound = PrivateTrunk.Outbound! with { Transport = SipTransportProtocol.Tcp } }, registration]
        });

        IReadOnlyList<CapturedLog> warnings = logs.WithId(TrunkTransportNotListening);
        Assert.Equal([("asterisk", SipTransportProtocol.Tcp), ("pbx", SipTransportProtocol.Tls)], warnings.Select(w => ((string)w["Trunk"]!, (SipTransportProtocol)w["Transport"]!)));
    }

    [Fact]
    public async Task TrunkTransportNotListening_DoesNotFire_WithTheListener_OrWithoutATransport()
    {
        CapturingLoggerFactory listening = await CheckAsync(o => o with
        {
            Listeners = [Listener(SipTransportProtocol.Udp), Listener(SipTransportProtocol.Tls)],
            Calls = FixedMedia,
            Trunks = [PrivateTrunk with { Outbound = PrivateTrunk.Outbound! with { Transport = SipTransportProtocol.Tls } }]
        });
        Assert.Empty(listening.WithId(TrunkTransportNotListening));

        CapturingLoggerFactory selected = await CheckAsync(o => o with { Calls = FixedMedia, Trunks = [PrivateTrunk, PrivateTrunk with { Name = "udp", Outbound = PrivateTrunk.Outbound! with { Transport = SipTransportProtocol.Udp } }] });
        Assert.Empty(selected.WithId(TrunkTransportNotListening));
    }

    // ---- a clean configuration and the summary ----

    [Fact]
    public async Task ACleanPublicConfiguration_HasNoWarnings()
    {
        CapturingLoggerFactory logs = await CheckAsync(o => o with
        {
            Listeners = [WildcardUdp],
            Calls = SipMediaDefaults with { BindAddress = IPAddress.Any, Ports = new UdpPortRange(40000, 40100) },
            Trunks = [SipTrunkPresets.TwilioElasticSipTrunking("twilio", "acme", null, ["+15551110000"])],
            PublicAddress = "203.0.113.7"
        });

        Assert.DoesNotContain(logs.Entries, entry => entry.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task Start_LogsOneSummary_ThenTheWarnings_AndStopIsLogged()
    {
        var logs = new CapturingLoggerFactory(LogLevel.Information);
        EndpointNode node = await EndpointNode.StartAsync("summary", configure: o => o with
        {
            Name = "edge-1",
            LoggerFactory = logs,
            Calls = SipMediaDefaults with { BindAddress = IPAddress.Any, Ports = null },
            Trunks = [PrivateTrunk with { Outbound = PrivateTrunk.Outbound! with { MaxConcurrentCalls = 5, MaxCallsPerSecond = 2 } }]
        }, maxCalls: 7);

        CapturedLog started = Assert.Single(logs.WithId(3000));
        Assert.Equal(LogLevel.Information, started.Level);
        Assert.Equal("HPD.Calls.Sip.SipEndpoint", started.Category);
        Assert.Equal("edge-1", started["Endpoint"]);
        Assert.Contains("Udp 127.0.0.1:" + node.Port, (string)started["Listeners"]!, StringComparison.Ordinal);
        Assert.Contains("bind 0.0.0.0, advertised none, ports any", (string)started["Media"]!, StringComparison.Ordinal);
        Assert.Contains("asterisk (outbound to 10.0.0.5, at most 5 calls, at most 2 calls per second)", (string)started["Trunks"]!, StringComparison.Ordinal);
        Assert.Contains("host calls 7", (string)started["Limits"]!, StringComparison.Ordinal);
        CapturedLog portRange = Assert.Single(logs.WithId(NoMediaPortRange));
        Assert.Equal("edge-1", portRange["Endpoint"]);
        Assert.True(logs.Entries.ToList().IndexOf(started) < logs.Entries.ToList().IndexOf(portRange));

        await node.DisposeAsync();
        CapturedLog stopped = Assert.Single(logs.WithId(3001));
        Assert.Equal(LogLevel.Information, stopped.Level);
    }

    private static async Task<CapturingLoggerFactory> CheckAsync(Func<SipEndpointOptions, SipEndpointOptions> configure)
    {
        var logs = new CapturingLoggerFactory(LogLevel.Debug);
        await using var host = new CallHost((_, _) => Task.CompletedTask);
        SipEndpointOptions options = configure(Options(SipTransportProtocol.Udp) with { Calls = FixedMedia with { BindAddress = IPAddress.Loopback } }) with { LoggerFactory = logs };
        await using var endpoint = new SipEndpoint(host, options);
        endpoint.CheckConfiguration();
        return logs;
    }
}
