#nullable enable

using System.Net;

namespace HPD.Media.Sip.Tests.Ua;

/// <summary>Stack options and limits are validated up front and mapped onto the layers (design 11.1).</summary>
public sealed class SipStackOptionsTests
{
    private static SipStackOptions Valid() => new()
    {
        Listeners = [new SipListenerOptions { Protocol = SipTransportProtocol.Udp, EndPoint = new IPEndPoint(IPAddress.Loopback, 0) }]
    };

    [Fact]
    public void DefaultsAreValid()
    {
        SipStackOptions options = Valid();
        options.Validate();
        Assert.Equal("HPD", options.UserAgent);
        Assert.Equal(TimeSpan.Zero, options.TryingDelay);
        Assert.True(options.AcceptAnyRequestUri);
        Assert.Same(SipRedaction.Default, options.TraceRedaction);
        Assert.Equal(SipReliableProvisionals.WhenRequired, options.ReliableProvisionals);
        Assert.Equal(10_000, options.Limits.MaxServerTransactions);
        Assert.Equal(100, options.Limits.NewRequestsPerSecondPerSource);
        Assert.Equal(200, options.Limits.NewRequestBurstPerSource);
        Assert.Equal(10, options.Limits.StatelessErrorsPerSecondPerSource);
        Assert.Equal(4_096, options.Limits.InboundQueueCapacity);
        Assert.Equal(256, options.Limits.DialogQueueCapacity);
    }

    public static TheoryData<string> InvalidCases => new()
    {
        "no listeners", "null listener", "bad listener", "empty user agent", "user agent with CRLF", "bad timers", "bad limits",
        "receive buffer below message", "tel outbound proxy", "udp threshold", "negative trying delay", "zero keep-alive",
        "empty local domain", "no session types", "bad session type", "auth challenges ACK", "bad session timers"
    };

    [Theory]
    [MemberData(nameof(InvalidCases))]
    public void InvalidOptionsAreRejected(string invalid)
    {
        SipStackOptions options = invalid switch
        {
            "no listeners" => Valid() with { Listeners = [] },
            "null listener" => Valid() with { Listeners = [null!] },
            "bad listener" => Valid() with { Listeners = [new SipListenerOptions { Protocol = SipTransportProtocol.Tls }] },
            "empty user agent" => Valid() with { UserAgent = " " },
            "user agent with CRLF" => Valid() with { UserAgent = "a\r\nb" },
            "bad timers" => Valid() with { Timers = new SipTimerOptions { T1 = TimeSpan.Zero } },
            "bad limits" => Valid() with { Limits = new SipLimits { MaxDialogs = 0 } },
            "receive buffer below message" => Valid() with { Limits = new SipLimits { MaxConnectionReceiveBytes = 1000 } },
            "tel outbound proxy" => Valid() with { OutboundProxy = SipUri.Parse("tel:+1555") },
            "udp threshold" => Valid() with { UdpSizeThreshold = 0 },
            "negative trying delay" => Valid() with { TryingDelay = TimeSpan.FromSeconds(-1) },
            "zero keep-alive" => Valid() with { UdpKeepAliveInterval = TimeSpan.Zero },
            "empty local domain" => Valid() with { LocalDomains = [""] },
            "no session types" => Valid() with { SessionContentTypes = [] },
            "bad session type" => Valid() with { SessionContentTypes = ["not a type"] },
            "auth challenges ACK" => Valid() with
            {
                InboundAuthentication = new SipInboundAuthenticationOptions
                {
                    Server = new SipDigestServer(new SipDigestServerOptions { Realm = "r", Key = new byte[32] }),
                    Lookup = (_, _, _) => ValueTask.FromResult<SipDigestSecret?>(null),
                    Methods = [SipMethod.Ack]
                }
            },
            "bad session timers" => Valid() with { SessionTimers = new SipSessionTimerOptions { MinSE = TimeSpan.FromSeconds(10) } },
            _ => throw new ArgumentOutOfRangeException(nameof(invalid))
        };
        Assert.ThrowsAny<ArgumentException>(options.Validate);
    }

    [Fact]
    public async Task StartRejectsInvalidOptionsBeforeBinding()
    {
        await Assert.ThrowsAnyAsync<ArgumentException>(() => SipStack.StartAsync(Valid() with { UserAgent = "" }).AsTask());
    }

    [Fact]
    public void TransportOptionsFollowTheStackOptions()
    {
        SipStackOptions options = Valid() with
        {
            UdpSizeThreshold = 1200,
            SwitchLargeRequestsToTcp = false,
            AdvertiseAlias = false,
            StreamKeepAliveInterval = TimeSpan.FromSeconds(45),
            UdpKeepAliveInterval = TimeSpan.FromSeconds(20),
            RespondToStunBindingRequests = false,
            Limits = new SipLimits
            {
                Parser = new SipParserLimits { MaxMessageBytes = 32_768 },
                MaxConnections = 10,
                MaxConnectionsPerRemoteAddress = 2,
                MaxConnectionReceiveBytes = 65_536,
                MaxConnectionWriteQueueBytes = 65_536
            }
        };
        SipTransportOptions transport = options.ToTransportOptions();
        transport.Validate();
        Assert.Equal(1200, transport.UdpSizeThreshold);
        Assert.False(transport.SwitchLargeRequestsToTcp);
        Assert.False(transport.AdvertiseAlias);
        Assert.Equal(TimeSpan.FromSeconds(45), transport.StreamKeepAliveInterval);
        Assert.Equal(TimeSpan.FromSeconds(20), transport.UdpKeepAliveInterval);
        Assert.False(transport.RespondToStunBindingRequests);
        Assert.Equal(32_768, transport.MaxMessageBytes);
        Assert.Equal(10, transport.MaxConnections);
        Assert.Equal(2, transport.MaxConnectionsPerRemoteAddress);
        Assert.Equal(65_536, transport.MaxConnectionReceiveBytes);
        Assert.Equal(65_536, transport.MaxConnectionWriteQueueBytes);
        Assert.Same(options.TimeProvider, transport.TimeProvider);
    }

    [Fact]
    public async Task TimersAreChangeableAtRuntime()
    {
        await using StackHarness harness = StackHarness.Create(o => o with { Timers = new SipTimerOptions { T1 = TimeSpan.FromMilliseconds(250) } });
        Assert.Equal(TimeSpan.FromMilliseconds(250), harness.Stack.Timers.T1);
        harness.Stack.Timers = new SipTimerOptions { T1 = TimeSpan.FromMilliseconds(100) };
        Assert.Equal(TimeSpan.FromMilliseconds(100), harness.Stack.Timers.T1);
        Assert.ThrowsAny<ArgumentException>(() => harness.Stack.Timers = new SipTimerOptions { T1 = TimeSpan.Zero });
    }
}
