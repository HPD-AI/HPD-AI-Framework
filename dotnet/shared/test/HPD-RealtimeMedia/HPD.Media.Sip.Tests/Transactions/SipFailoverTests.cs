#nullable enable

using System.Net;
using static HPD.Media.Sip.Tests.Transactions.TransactionHarness;

namespace HPD.Media.Sip.Tests.Transactions;

/// <summary>
/// Failover across resolved targets (RFC 3263 section 4.3; design 5 step 7), ported from pjsip's SRV failover cases
/// (<c>pjt/srv_failover_test.c:884-975</c>): three servers that answer 200, 503, 503 with Retry-After, 100 only, never
/// (silent), or are closed (nothing listens; on TCP the connection is refused).
/// </summary>
public sealed class SipFailoverTests
{
    private enum Mode
    {
        Ok,
        Busy,
        BusyRetryAfter,
        Silent,
        Trying,
        Closed
    }

    private static readonly IPAddress[] Servers = [IPAddress.Parse("192.0.2.11"), IPAddress.Parse("192.0.2.12"), IPAddress.Parse("192.0.2.13")];

    private sealed class Case
    {
        public required TransactionHarness Harness { get; init; }

        public required SipTransactionLayer Alice { get; init; }

        public required RawPeer?[] Peers { get; init; }

        public required ISipClientTransaction Transaction { get; init; }

        public bool Reached(int server) => Peers[server] is { } peer && peer.Received.Any(r => r.IsRequest && !r.StartLine.StartsWith("ACK", StringComparison.Ordinal));

        public string Reach => string.Concat(Enumerable.Range(0, 3).Select(i => Reached(i) ? (i + 1).ToString() : "-"));
    }

    private static Case Run(bool tcp, Mode[] modes, string method = "OPTIONS", SipTimerOptions? timers = null, Action<TransactionHarness>? configure = null, TimeSpan? duration = null, bool expectFinal = true)
    {
        var harness = new TransactionHarness();
        configure?.Invoke(harness);
        SipTransactionLayer alice = harness.Layer(Alice, new RecordingUser(), timers is null ? null : new SipTransactionLayerOptions { Timers = timers });
        var peers = new RawPeer?[3];
        var targets = new SipTarget[3];
        for (int i = 0; i < 3; i++)
        {
            var endPoint = new IPEndPoint(Servers[i], 5060);
            targets[i] = new SipTarget(tcp ? SipTransportProtocol.Tcp : SipTransportProtocol.Udp, endPoint, null, "pool.example.com");
            if (modes[i] == Mode.Closed)
            {
                continue;
            }

            RawPeer peer = harness.Peer(endPoint);
            Mode mode = modes[i];
            peer.AutoReply = received =>
            {
                if (!received.IsRequest || received.StartLine.StartsWith("ACK", StringComparison.Ordinal))
                {
                    return null;
                }

                return mode switch
                {
                    Mode.Ok => RawPeer.Respond(received, 200),
                    Mode.Busy => RawPeer.Respond(received, 503),
                    Mode.BusyRetryAfter => RawPeer.Respond(received, 503, "peer1", "Retry-After: 60"),
                    Mode.Trying => RawPeer.Respond(received, 100, toTag: null),
                    _ => null
                };
            };
            peers[i] = peer;
        }

        harness.Resolver.Add("pool.example.com", targets);
        ISipClientTransaction transaction = alice.SendRequest(Request(SipMethod.Parse(method), "sip:bob@pool.example.com"), null);
        harness.Clock.Advance(duration ?? TimeSpan.FromSeconds(200));
        if (expectFinal)
        {
            Assert.True(transaction.FinalResponse.IsCompleted);
            Assert.True(alice.TablesEmpty);
        }

        return new Case { Harness = harness, Alice = alice, Peers = peers, Transaction = transaction };
    }

    [Fact]
    public void UdpFirstServerAnswers()
    {
        Case run = Run(tcp: false, [Mode.Ok, Mode.Ok, Mode.Ok]);
        Assert.Equal(200, Final(run.Transaction).StatusCode);
        Assert.Equal("1--", run.Reach);
        Assert.Empty(run.Harness.Resolver.Failures);
    }

    [Fact]
    public void UdpSilentFirstServerFailsOverAtTimerFAndIsReported()
    {
        Case run = Run(tcp: false, [Mode.Silent, Mode.Ok, Mode.Ok]);
        Assert.Equal(200, Final(run.Transaction).StatusCode);
        Assert.Equal("12-", run.Reach);
        (SipTarget failed, TimeSpan? retryAfter) = Assert.Single(run.Harness.Resolver.Failures);
        Assert.Equal(Servers[0], failed.EndPoint.Address);
        Assert.Null(retryAfter);
        Assert.Equal(1, run.Alice.Statistics.Failovers);

        // Each attempt is a new client transaction with a new branch; the second one starts at Timer F (32 s).
        string branch1 = run.Peers[0]!.Received[0].Request.TopVia!.Branch!;
        RawReceived second = run.Peers[1]!.Received[0];
        Assert.NotEqual(branch1, second.Request.TopVia!.Branch);
        Assert.Equal(32, second.At.TotalSeconds);
        Assert.Equal(second.Request.TopVia!.Branch, run.Transaction.Request.TopVia!.Branch);
    }

    [Fact]
    public void UdpFirstServer503WithoutRetryAfterFailsOverWithoutBeingRemembered()
    {
        Case run = Run(tcp: false, [Mode.Busy, Mode.Ok, Mode.Ok]);
        Assert.Equal(200, Final(run.Transaction).StatusCode);
        Assert.Equal("12-", run.Reach);
        Assert.Empty(run.Harness.Resolver.Failures);
        Assert.Equal([200], Drain(run.Transaction).Select(r => r.StatusCode));   // the 503 never reaches the user
    }

    [Fact]
    public void UdpFirstServer503WithRetryAfterIsParked()
    {
        Case run = Run(tcp: false, [Mode.BusyRetryAfter, Mode.Ok, Mode.Ok]);
        Assert.Equal(200, Final(run.Transaction).StatusCode);
        (SipTarget failed, TimeSpan? retryAfter) = Assert.Single(run.Harness.Resolver.Failures);
        Assert.Equal(Servers[0], failed.EndPoint.Address);
        Assert.Equal(TimeSpan.FromSeconds(60), retryAfter);
    }

    [Fact]
    public void UdpSilentFirstServerAndTheOthers503WithRetryAfterEndWithThePeers503()
    {
        Case run = Run(tcp: false, [Mode.Silent, Mode.BusyRetryAfter, Mode.BusyRetryAfter]);
        SipResponse final = Final(run.Transaction);
        Assert.Equal(503, final.StatusCode);
        Assert.True(final.IsReceived);   // the peer's 503, not a synthesized one
        Assert.Equal(SipClientTransactionFailure.None, run.Transaction.Failure);
        Assert.Equal("123", run.Reach);
        Assert.Equal(3, run.Harness.Resolver.Failures.Count);
    }

    [Fact]
    public void UdpAllServers503EndsWith503()
    {
        Case run = Run(tcp: false, [Mode.Busy, Mode.Busy, Mode.Busy]);
        Assert.Equal(503, Final(run.Transaction).StatusCode);
        Assert.Equal("123", run.Reach);
    }

    [Fact]
    public void UdpTwoSilentServersThenTheThirdAnswers()
    {
        Case run = Run(tcp: false, [Mode.Silent, Mode.Silent, Mode.Ok]);
        Assert.Equal(200, Final(run.Transaction).StatusCode);
        Assert.Equal("123", run.Reach);
        Assert.Equal(2, run.Harness.Resolver.Failures.Count);
    }

    [Fact]
    public void UdpFirstServerThatAnswers100OnlyIsNotFailedOver()
    {
        Case run = Run(tcp: false, [Mode.Trying, Mode.Ok, Mode.Ok]);
        Assert.Equal(408, Final(run.Transaction).StatusCode);
        Assert.Equal("1--", run.Reach);
        Assert.Empty(run.Harness.Resolver.Failures);
    }

    [Fact]
    public void UdpAllSilentEndsWith408()
    {
        Case run = Run(tcp: false, [Mode.Silent, Mode.Silent, Mode.Silent]);
        Assert.Equal(408, Final(run.Transaction).StatusCode);
        Assert.Equal(SipClientTransactionFailure.Timeout, run.Transaction.Failure);
        Assert.Equal(3, run.Harness.Resolver.Failures.Count);
    }

    [Fact]
    public void TheRetryKeepsThePublicAddressInVia()
    {
        Case run = Run(tcp: false, [Mode.Busy, Mode.Ok, Mode.Ok]);
        Assert.Equal("192.0.2.1", run.Peers[1]!.Received[0].Request.TopVia!.Host);
        Assert.Equal(5060, run.Peers[1]!.Received[0].Request.TopVia!.Port);
    }

    [Fact]
    public void TcpClosedFirstServerFailsOverAtOnceAndIsReported()
    {
        Case run = Run(tcp: true, [Mode.Closed, Mode.Ok, Mode.Ok]);
        Assert.Equal(200, Final(run.Transaction).StatusCode);
        Assert.Equal("-2-", run.Reach);
        Assert.Equal(0, run.Peers[1]!.Received[0].At.TotalSeconds);
        Assert.Equal(Servers[0], Assert.Single(run.Harness.Resolver.Failures).Target.EndPoint.Address);
    }

    [Fact]
    public void TcpSilentFirstServerFailsOverAtTimerF()
    {
        Case run = Run(tcp: true, [Mode.Silent, Mode.Ok, Mode.Ok]);
        Assert.Equal(200, Final(run.Transaction).StatusCode);
        Assert.Equal("12-", run.Reach);
        Assert.Single(run.Peers[0]!.Received);   // no retransmission over TCP
    }

    [Fact]
    public void TcpFirstServer503FailsOver()
    {
        Case run = Run(tcp: true, [Mode.Busy, Mode.Ok, Mode.Ok]);
        Assert.Equal(200, Final(run.Transaction).StatusCode);
        Assert.Equal("12-", run.Reach);
    }

    [Fact]
    public void TcpClosedFirstServerAndTwoSilentOnesEndWith408()
    {
        Case run = Run(tcp: true, [Mode.Closed, Mode.Silent, Mode.Silent]);
        Assert.Equal(408, Final(run.Transaction).StatusCode);
        Assert.Equal("-23", run.Reach);
    }

    [Fact]
    public void TcpClosedFirstServerAndA503SecondReachTheThird()
    {
        Case run = Run(tcp: true, [Mode.Closed, Mode.Busy, Mode.Ok]);
        Assert.Equal(200, Final(run.Transaction).StatusCode);
        Assert.Equal("-23", run.Reach);
    }

    [Fact]
    public void TcpAllClosedEndsWithASynthesized503()
    {
        Case run = Run(tcp: true, [Mode.Closed, Mode.Closed, Mode.Closed]);
        SipResponse final = Final(run.Transaction);
        Assert.Equal(503, final.StatusCode);
        Assert.False(final.IsReceived);
        Assert.Equal(SipClientTransactionFailure.TransportError, run.Transaction.Failure);
        Assert.Equal(3, run.Harness.Resolver.Failures.Count);
    }

    [Fact]
    public void AnAddressListedTwiceIsSentTheRequestOnce()
    {
        // pjt/srv_failover_test.c:979-1010.
        var harness = new TransactionHarness();
        SipTransactionLayer alice = harness.Layer(Alice, new RecordingUser());
        RawPeer first = harness.Peer(new IPEndPoint(Servers[0], 5060));
        first.AutoReply = received => RawPeer.Respond(received, 503);
        RawPeer second = harness.Peer(new IPEndPoint(Servers[1], 5060));
        second.AutoReply = received => RawPeer.Respond(received, 200);
        harness.Resolver.Add("dup.example.com", FakeResolver.Udp("192.0.2.11"), FakeResolver.Udp("192.0.2.11"), FakeResolver.Udp("192.0.2.12"));
        ISipClientTransaction transaction = alice.SendRequest(Request(SipMethod.Options, "sip:bob@dup.example.com"), null);
        harness.Clock.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal(200, Final(transaction).StatusCode);
        Assert.Single(first.Received);
    }

    [Fact]
    public void Invite503IsAcknowledgedBeforeTheNextTarget()
    {
        Case run = Run(tcp: false, [Mode.Busy, Mode.Ok, Mode.Ok], method: "INVITE");
        Assert.Equal(200, Final(run.Transaction).StatusCode);
        RawPeer first = run.Peers[0]!;
        RawReceived ack = Assert.Single(first.Requests("ACK"));
        Assert.Equal(first.Received[0].Request.TopVia!.Branch, ack.Request.TopVia!.Branch);
        Assert.Empty(run.Peers[1]!.Requests("ACK"));   // a 2xx is the user's to acknowledge
    }

    [Fact]
    public void InviteFailoverTimeoutMovesOnBeforeTimerB()
    {
        var timers = new SipTimerOptions { InviteFailoverTimeout = TimeSpan.FromSeconds(4) };
        Case run = Run(tcp: false, [Mode.Silent, Mode.Ok, Mode.Ok], method: "INVITE", timers: timers);
        Assert.Equal(200, Final(run.Transaction).StatusCode);
        Assert.Equal(4, run.Peers[1]!.Received[0].At.TotalSeconds);
        Assert.Equal(1, run.Alice.Statistics.GetTimeouts(Diagnostics.SipTransactionTimer.InviteFailover));
        Assert.Equal([0, 0.5, 1.5, 3.5], run.Peers[0]!.Received.Select(r => r.At.TotalSeconds));
    }

    [Fact]
    public void InviteFailoverTimeoutOnTheLastTargetEndsTheTransaction()
    {
        var timers = new SipTimerOptions { InviteFailoverTimeout = TimeSpan.FromSeconds(4) };
        Case run = Run(tcp: false, [Mode.Silent, Mode.Silent, Mode.Silent], method: "INVITE", timers: timers);
        Assert.Equal(408, Final(run.Transaction).StatusCode);
        Assert.Equal(8, run.Peers[2]!.Received[0].At.TotalSeconds);
        Assert.Equal(3, run.Alice.Statistics.GetTimeouts(Diagnostics.SipTransactionTimer.InviteFailover));
    }

    [Fact]
    public void AProvisionalStopsTheInviteFailoverTimeout()
    {
        var timers = new SipTimerOptions { InviteFailoverTimeout = TimeSpan.FromSeconds(4) };
        Case run = Run(tcp: false, [Mode.Trying, Mode.Ok, Mode.Ok], method: "INVITE", timers: timers, duration: TimeSpan.FromSeconds(60), expectFinal: false);
        Assert.Equal("1--", run.Reach);
        Assert.Equal(SipClientTransactionState.Proceeding, run.Transaction.State);
    }
}
