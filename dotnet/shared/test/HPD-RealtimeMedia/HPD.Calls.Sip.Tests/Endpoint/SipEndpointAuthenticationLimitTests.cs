#nullable enable

using System.Net;
using System.Net.Sockets;
using HPD.Calls.Sip.Tests.Calls;
using HPD.Media.Sip;
using static HPD.Calls.Sip.Tests.Endpoint.EndpointKit;

namespace HPD.Calls.Sip.Tests.Endpoint;

/// <summary>
/// The endpoint's per-source limits on digest challenges and failed credentials (<see cref="SipAuthenticationLimits"/>): a
/// flooding source stops being challenged while another source is still challenged and connects; a source that authenticates
/// is never limited; the tracked state stays bounded.
/// </summary>
public sealed class SipEndpointAuthenticationLimitTests
{
    private static readonly SipCredentials TrunkCredentials = Credentials("trunk-user", "s3cret");

    [Fact]
    public async Task FloodFromOneSource_IsLimitedTo403WithoutChallenge_WhileAnotherSourceIsChallengedAndConnects()
    {
        // The limits are per source address, so the two sources need two addresses: two IPv4 loopback ones, or ::1 for the second.
        IPAddress otherSource = SecondLoopbackSource();
        bool otherIsIPv6 = otherSource.AddressFamily == AddressFamily.InterNetworkV6;
        SipListenerOptions[] listeners = otherIsIPv6
            ? [Listener(SipTransportProtocol.Udp), new SipListenerOptions { Protocol = SipTransportProtocol.Udp, EndPoint = new IPEndPoint(otherSource, 0) }]
            : [Listener(SipTransportProtocol.Udp)];
        await using EndpointNode callee = await EndpointNode.StartAsync("callee", configure: o => o with
        {
            Listeners = [.. listeners],
            Trunks = [AuthenticatedLoopback()],
            AuthenticationLimits = new SipAuthenticationLimits { MaxFailures = 5, Window = TimeSpan.FromSeconds(30) }
        });
        await using ScriptedSipPeer attacker = ScriptedSipPeer.Start(new ScriptedSipPeerOptions { BindAddress = IPAddress.Loopback, Manual = true });
        var target = new IPEndPoint(IPAddress.Loopback, callee.Port);

        // Unauthenticated INVITEs from 127.0.0.1: the first five are challenged, the rest get a bare 403.
        var statuses = new List<(int Status, bool Challenge)>();
        for (int i = 0; i < 12; i++)
        {
            SipWireMessage invite = attacker.CreateInvite($"sip:+15552220000@127.0.0.1:{callee.Port}", sdp: null);
            string branch = invite.TopVia!.Branch!;
            await attacker.SendRawAsync(invite.ToBytes(), target);
            ScriptedSipDatagram response = await attacker.TakeAsync(message => !message.IsRequest && message.StatusCode >= 300 && message.TopVia?.Branch == branch);
            await attacker.SendRawAsync(attacker.CreateAck(invite, response.Wire).ToBytes(), target);
            statuses.Add((response.Wire.StatusCode, response.Wire.Get("WWW-Authenticate") is not null));
        }

        Assert.Equal(Enumerable.Repeat((401, true), 5), statuses.Take(5));
        Assert.Equal(Enumerable.Repeat((403, false), 7), statuses.Skip(5));
        SipEndpointStatistics limited = callee.Endpoint.Statistics;
        Assert.Equal(5, limited.ChallengesSent);
        Assert.Equal(7, limited.AuthenticationRateLimited);
        Assert.Equal(1, limited.TrackedSources);

        // Even the right password from the limited source is not checked while it is limited (nothing to brute-force).
        await using EndpointNode limitedCaller = await EndpointNode.StartAsync("limited", configure: o => o with
        {
            Trunks = [callee.TrunkTo(configure: outbound => outbound with { Credentials = TrunkCredentials })]
        });
        SipCall refused = await limitedCaller.Endpoint.PlaceCallAsync(Dial("+15552220000"));
        Assert.Equal(HPD.Calls.CallFailure.Declined, await OutcomeAsync(refused));
        Assert.Equal(403, refused.Termination?.StatusCode);

        // Another source is still challenged, answers, and connects.
        string address = otherIsIPv6
            ? $"[::1]:{callee.Endpoint.Stack.Listeners.Single(listener => listener.AddressFamily == AddressFamily.InterNetworkV6).BoundEndPoint.Port}"
            : callee.Address;
        await using EndpointNode caller = await EndpointNode.StartAsync("caller", configure: o => o with
        {
            Listeners = [new SipListenerOptions { Protocol = SipTransportProtocol.Udp, EndPoint = new IPEndPoint(otherSource, 0) }],
            Trunks = [new SipTrunk { Name = "callee", Outbound = new SipOutboundTrunk { Address = address, Numbers = ["+15551110000"], Credentials = TrunkCredentials } }]
        });
        SipCall call = await caller.Endpoint.PlaceCallAsync(Dial("+15552220000"));
        await call.WaitForConnectedAsync().WithTimeout();
        Assert.Equal(6, callee.Endpoint.Statistics.ChallengesSent);
        await call.HangUpAsync();
    }

    [Fact]
    public async Task LimitedSourceBeyondTheRefusalRate_IsDroppedWithoutAnyFinalResponse()
    {
        await using EndpointNode callee = await EndpointNode.StartAsync("callee", configure: o => o with
        {
            Trunks = [AuthenticatedLoopback()],
            AuthenticationLimits = new SipAuthenticationLimits { MaxFailures = 1, Window = TimeSpan.FromSeconds(30) }
        });
        await using ScriptedSipPeer attacker = ScriptedSipPeer.Start(new ScriptedSipPeerOptions { BindAddress = IPAddress.Loopback, Manual = true });
        var target = new IPEndPoint(IPAddress.Loopback, callee.Port);

        // One challenged INVITE puts the source over its limit.
        SipWireMessage first = attacker.CreateInvite($"sip:+15552220000@127.0.0.1:{callee.Port}", sdp: null);
        await attacker.SendRawAsync(first.ToBytes(), target);
        ScriptedSipDatagram challenge = await attacker.TakeAsync(m => !m.IsRequest && m.StatusCode == 401 && m.TopVia?.Branch == first.TopVia!.Branch);
        await attacker.SendRawAsync(attacker.CreateAck(first, challenge.Wire).ToBytes(), target);

        // A burst of 40 INVITEs, sent back to back: at most 10 bare 403s per second, the rest dropped with no final response.
        long mark = attacker.Mark();
        var branches = new HashSet<string>(StringComparer.Ordinal);
        var started = System.Diagnostics.Stopwatch.StartNew();
        for (int i = 0; i < 40; i++)
        {
            SipWireMessage invite = attacker.CreateInvite($"sip:+15552220000@127.0.0.1:{callee.Port}", sdp: null);
            branches.Add(invite.TopVia!.Branch!);
            await attacker.SendRawAsync(invite.ToBytes(), target);
        }

        TimeSpan sending = started.Elapsed;
        await Task.Delay(TimeSpan.FromSeconds(2));
        IReadOnlyList<ScriptedSipDatagram> finals = attacker.Since(mark, m => !m.IsRequest && m.StatusCode >= 300 && m.TopVia?.Branch is { } b && branches.Contains(b));

        Assert.All(finals, f => Assert.Equal(403, f.Wire.StatusCode));
        Assert.All(finals, f => Assert.Null(f.Wire.Get("WWW-Authenticate")));
        // Unacknowledged 403s are retransmitted (RFC 3261 17.2.1), so count the INVITEs that were answered, not the datagrams.
        int answered = finals.Select(f => f.Wire.TopVia!.Branch!).Distinct(StringComparer.Ordinal).Count();
        int allowed = 10 * ((int)Math.Ceiling(sending.TotalSeconds) + 1);
        Assert.InRange(answered, 1, allowed);
        Assert.True(answered < 40, $"every INVITE got a final response ({answered}) in {sending.TotalMilliseconds:F0} ms");
        Assert.Equal(40, callee.Endpoint.Statistics.AuthenticationRateLimited);
    }

    [Fact]
    public async Task SourceThatAuthenticates_IsNeverLimited()
    {
        await using EndpointNode callee = await EndpointNode.StartAsync("callee", configure: o => o with
        {
            Trunks = [AuthenticatedLoopback()],
            AuthenticationLimits = new SipAuthenticationLimits { MaxFailures = 2 }
        });
        await using EndpointNode caller = await EndpointNode.StartAsync("caller", configure: o => o with
        {
            Trunks = [callee.TrunkTo(configure: outbound => outbound with { Credentials = TrunkCredentials })]
        });

        // Each call is challenged once (an unauthenticated INVITE) and then verifies, which clears the source's count.
        for (int i = 0; i < 6; i++)
        {
            SipCall call = await caller.Endpoint.PlaceCallAsync(Dial("+15552220000"));
            await call.WaitForConnectedAsync().WithTimeout();
            await call.HangUpAsync();
        }

        Assert.Equal(6, callee.Endpoint.Statistics.ChallengesSent);
        Assert.Equal(0, callee.Endpoint.Statistics.AuthenticationRateLimited);
        Assert.Equal(0, callee.Endpoint.Statistics.TrackedSources);
    }

    [Fact]
    public void Limiter_SlidingWindow_SuccessResets_StateBoundedWithOverflow()
    {
        var clock = new ManualTime();
        var limiter = new SipAuthenticationLimiter(new SipAuthenticationLimits { MaxFailures = 3, Window = TimeSpan.FromSeconds(10), MaxSources = 4 }, clock);
        IPAddress a = IPAddress.Parse("192.0.2.1");

        for (int i = 0; i < 3; i++)
        {
            Assert.False(limiter.IsLimited(a));
            limiter.RecordFailure(a);
        }

        Assert.True(limiter.IsLimited(a));
        Assert.True(limiter.IsLimited(IPAddress.Parse("::ffff:192.0.2.1")), "an IPv4-mapped address is the same source");

        // Half a window later the previous window still weighs half: 3 * 0.5 = 1.5 < 3.
        clock.Advance(TimeSpan.FromSeconds(15));
        Assert.False(limiter.IsLimited(a));
        limiter.RecordFailure(a);
        limiter.RecordFailure(a);
        Assert.True(limiter.IsLimited(a));

        // A success clears the source.
        limiter.RecordSuccess(a);
        Assert.False(limiter.IsLimited(a));

        // A flood of distinct sources: at most MaxSources entries; the rest share the overflow entry and are limited together.
        for (int i = 0; i < 1000; i++)
        {
            limiter.RecordFailure(IPAddress.Parse($"198.51.{i / 256}.{i % 256}"));
            Assert.True(limiter.TrackedSources <= 4);
        }

        Assert.Equal(4, limiter.TrackedSources);
        Assert.True(limiter.IsLimited(IPAddress.Parse("203.0.113.7")), "new sources share the saturated overflow entry");

        // Idle entries are evicted after two windows, and new sources get their own entries again.
        clock.Advance(TimeSpan.FromSeconds(25));
        limiter.RecordFailure(IPAddress.Parse("203.0.113.8"));
        Assert.Equal(1, limiter.TrackedSources);
        Assert.False(limiter.IsLimited(IPAddress.Parse("203.0.113.8")));
    }

    [Fact]
    public void Limits_AreValidated()
    {
        var host = new HPD.Calls.CallHost((_, _) => Task.CompletedTask);
        SipEndpointOptions valid = Options(SipTransportProtocol.Udp);
        Assert.Throws<ArgumentOutOfRangeException>(() => new SipEndpoint(host, valid with { AuthenticationLimits = new SipAuthenticationLimits { MaxFailures = 0 } }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SipEndpoint(host, valid with { AuthenticationLimits = new SipAuthenticationLimits { Window = TimeSpan.Zero } }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SipEndpoint(host, valid with { AuthenticationLimits = new SipAuthenticationLimits { MaxSources = 0 } }));
        Assert.Throws<ArgumentException>(() => new SipEndpoint(host, valid with { AuthenticationLimits = null! }));
    }

    /// <summary>
    /// A loopback address other than 127.0.0.1 this machine can bind: 127.0.0.2 (Linux and Windows route all of 127.0.0.0/8 to the
    /// loopback interface), else ::1 (macOS configures 127.0.0.1 only, and has IPv6).
    /// </summary>
    private static IPAddress SecondLoopbackSource()
    {
        var second = IPAddress.Parse("127.0.0.2");
        using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            probe.Bind(new IPEndPoint(second, 0));
            return second;
        }
        catch (SocketException exception) when (exception.SocketErrorCode == SocketError.AddressNotAvailable)
        {
            return IPAddress.IPv6Loopback;
        }
    }

    private static SipTrunk AuthenticatedLoopback() =>
        new()
        {
            Name = "loopback",
            Inbound = new SipInboundTrunk
            {
                AllowedSources = [SipAddressRange.Parse("127.0.0.0/8"), SipAddressRange.Parse("::1/128")],
                Authentication = TrunkCredentials
            }
        };

    /// <summary>A clock that moves only when told.</summary>
    private sealed class ManualTime : TimeProvider
    {
        private long now = 1_000_000;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => now;

        public void Advance(TimeSpan by) => now += by.Ticks;
    }
}
