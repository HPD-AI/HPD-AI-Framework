#nullable enable

using HPD.Media.Diagnostics;
using static HPD.Media.Sip.Tests.Transactions.TransactionHarness;

namespace HPD.Media.Sip.Tests.Transactions;

/// <summary>
/// Client transaction timers against RFC 3261 figures 5 and 6 (Timers A, B, D, E, F, K) and RFC 6026 (Timer M), with fake
/// time. pjsip's UAC checklist (<c>pjt/tsx_uac_test.c:35-74</c>) TEST1 "retransmit timer doubles for INVITE ... doubles and
/// caps off for non-INVITE ... precise ... correct timeout and retransmission count" is the first group.
/// </summary>
public sealed class SipClientTransactionTimerTests
{
    [Fact]
    public void InviteOverUdpRetransmitsWithTimerADoublingAndTimesOutWithTimerB()
    {
        var harness = new TransactionHarness();
        SipTransactionLayer alice = harness.Layer(Alice, new RecordingUser());
        harness.Peer(Bob);

        ISipClientTransaction transaction = alice.SendRequest(Request(SipMethod.Invite), null);
        harness.Clock.Advance(TimeSpan.FromSeconds(31.999));
        Assert.False(transaction.FinalResponse.IsCompleted);
        harness.Clock.Advance(TimeSpan.FromMilliseconds(1));

        Assert.Equal([0, 0.5, 1.5, 3.5, 7.5, 15.5, 31.5], Instants(harness.Sent(Alice, "INVITE ")));
        SipResponse final = Final(transaction);
        Assert.Equal(408, final.StatusCode);
        Assert.Equal(SipClientTransactionFailure.Timeout, transaction.Failure);
        Assert.Equal(SipClientTransactionState.Terminated, transaction.State);
        Assert.Equal(1, alice.Statistics.GetTimeouts(SipTransactionTimer.B));
        Assert.True(alice.TablesEmpty);
        Assert.Equal(0, harness.Clock.ArmedTimers);
    }

    [Theory]
    [InlineData(4)]
    [InlineData(12)]
    public void InviteRetransmissionsFollowTheRfcScheduleWhenTheClockWakesTimersLate(int latenessMilliseconds)
    {
        // Timer A's sends are due at 0, 1, 3, 7, 15, 31 and 63 T1, all before Timer B at 64 T1. A timer wakes up to 12 ms late here (macOS
        // coalesces timers and a busy pool delays them); each retransmission counts from when the last was due, so the lateness never adds
        // up and the seventh send still comes before Timer B. Early wake-ups never send early.
        var harness = new TransactionHarness();
        harness.Clock.TimerLateness = TimeSpan.FromMilliseconds(latenessMilliseconds);
        var timers = new SipTimerOptions { T1 = TimeSpan.FromMilliseconds(50) };
        SipTransactionLayer alice = harness.Layer(Alice, new RecordingUser(), new SipTransactionLayerOptions { Timers = timers });
        harness.Peer(Bob);

        ISipClientTransaction transaction = alice.SendRequest(Request(SipMethod.Invite), null);
        harness.Clock.Advance(TimeSpan.FromSeconds(3.5));

        double[] instants = Instants(harness.Sent(Alice, "INVITE "));
        double[] due = [0, 0.05, 0.15, 0.35, 0.75, 1.55, 3.15];
        Assert.Equal(7, instants.Length);
        double lateness = latenessMilliseconds / 1000.0;
        for (int i = 1; i < due.Length; i++)
        {
            Assert.InRange(instants[i], due[i] - 0.0005, due[i] + lateness + 0.0005);
        }

        Assert.Equal(408, Final(transaction).StatusCode);
        Assert.Equal(1, alice.Statistics.GetTimeouts(SipTransactionTimer.B));
    }

    [Fact]
    public void NonInviteOverUdpRetransmitsWithTimerECappedAtT2AndTimesOutWithTimerF()
    {
        var harness = new TransactionHarness();
        SipTransactionLayer alice = harness.Layer(Alice, new RecordingUser());
        harness.Peer(Bob);

        ISipClientTransaction transaction = alice.SendRequest(Request(SipMethod.Options), null);
        harness.Clock.Advance(TimeSpan.FromSeconds(32));

        Assert.Equal([0, 0.5, 1.5, 3.5, 7.5, 11.5, 15.5, 19.5, 23.5, 27.5, 31.5], Instants(harness.Sent(Alice, "OPTIONS ")));
        Assert.Equal(408, Final(transaction).StatusCode);
        Assert.Equal(SipClientTransactionFailure.Timeout, transaction.Failure);
        Assert.Equal(1, alice.Statistics.GetTimeouts(SipTransactionTimer.F));
        Assert.True(alice.TablesEmpty);
    }

    [Fact]
    public void NonInviteAfterAProvisionalRetransmitsEveryT2UntilTimerF()
    {
        var harness = new TransactionHarness();
        SipTransactionLayer alice = harness.Layer(Alice, new RecordingUser());
        RawPeer bob = harness.Peer(Bob);

        ISipClientTransaction transaction = alice.SendRequest(Request(SipMethod.Register), null);
        harness.Clock.AdvanceTo(TimeSpan.FromSeconds(1.6));
        bob.Reply(bob.Received[0], RawPeer.Respond(bob.Received[0], 100, toTag: null));
        harness.Clock.Advance(TimeSpan.Zero);
        Assert.Equal(SipClientTransactionState.Proceeding, transaction.State);

        harness.Clock.AdvanceTo(TimeSpan.FromSeconds(32));
        // Timer E was due at 3.5 s (interval 2 s); in Proceeding every later interval is T2 (RFC 3261 section 17.1.2.2).
        Assert.Equal([0, 0.5, 1.5, 3.5, 7.5, 11.5, 15.5, 19.5, 23.5, 27.5, 31.5], Instants(harness.Sent(Alice, "REGISTER ")));
        Assert.Equal(408, Final(transaction).StatusCode);
        Assert.Equal([100, 408], Drain(transaction).Select(r => r.StatusCode));
    }

    [Fact]
    public void NonInviteProvisionalBeforeTheCapSwitchesToT2Immediately()
    {
        var harness = new TransactionHarness();
        SipTransactionLayer alice = harness.Layer(Alice, new RecordingUser());
        RawPeer bob = harness.Peer(Bob);

        alice.SendRequest(Request(SipMethod.Options), null);
        harness.Clock.AdvanceTo(TimeSpan.FromSeconds(0.2));
        bob.Reply(bob.Received[0], RawPeer.Respond(bob.Received[0], 180, toTag: null));
        harness.Clock.AdvanceTo(TimeSpan.FromSeconds(10));

        // The armed 0.5 s fire happens, then T2 intervals.
        Assert.Equal([0, 0.5, 4.5, 8.5], Instants(harness.Sent(Alice, "OPTIONS ")));
    }

    [Fact]
    public void CustomTimersChangeEveryInstant()
    {
        var harness = new TransactionHarness();
        var timers = new SipTimerOptions { T1 = TimeSpan.FromMilliseconds(100), T2 = TimeSpan.FromMilliseconds(400), T4 = TimeSpan.FromSeconds(1) };
        SipTransactionLayer alice = harness.Layer(Alice, new RecordingUser(), new SipTransactionLayerOptions { Timers = timers });
        harness.Peer(Bob);

        ISipClientTransaction invite = alice.SendRequest(Request(SipMethod.Invite), null);
        ISipClientTransaction options = alice.SendRequest(Request(SipMethod.Options, callId: "c2"), null);
        harness.Clock.Advance(TimeSpan.FromSeconds(6.399));
        Assert.False(invite.FinalResponse.IsCompleted);
        Assert.False(options.FinalResponse.IsCompleted);
        harness.Clock.Advance(TimeSpan.FromMilliseconds(1));

        Assert.Equal([0, 0.1, 0.3, 0.7, 1.5, 3.1, 6.3], Instants(harness.Sent(Alice, "INVITE ")));
        double[] expected = [0, 0.1, 0.3, .. Enumerable.Range(0, 15).Select(i => Math.Round(0.7 + (0.4 * i), 3))];
        Assert.Equal(expected, Instants(harness.Sent(Alice, "OPTIONS ")));
        Assert.Equal(408, Final(invite).StatusCode);
        Assert.Equal(408, Final(options).StatusCode);
    }

    [Fact]
    public void ChangingTheLayerTimersAffectsOnlyLaterTransactions()
    {
        // Regression for the static capture of T1/T2 (ss/core/SIPTransactions/SIPTransactionEngine.cs:35-37).
        var harness = new TransactionHarness();
        SipTransactionLayer alice = harness.Layer(Alice, new RecordingUser());
        harness.Peer(Bob);

        ISipClientTransaction before = alice.SendRequest(Request(SipMethod.Options, callId: "before"), null);
        alice.Timers = new SipTimerOptions { T1 = TimeSpan.FromMilliseconds(50), T2 = TimeSpan.FromMilliseconds(200) };
        ISipClientTransaction after = alice.SendRequest(Request(SipMethod.Options, callId: "after"), null);

        harness.Clock.Advance(TimeSpan.FromSeconds(3.2));
        Assert.True(after.FinalResponse.IsCompleted);
        Assert.False(before.FinalResponse.IsCompleted);
        harness.Clock.Advance(TimeSpan.FromSeconds(28.8));
        Assert.True(before.FinalResponse.IsCompleted);
        Assert.Equal(TimeSpan.FromMilliseconds(50), alice.Timers.T1);
        Assert.Throws<ArgumentOutOfRangeException>(() => alice.Timers = new SipTimerOptions { T1 = TimeSpan.FromSeconds(-1) });
    }

    [Theory]
    [InlineData("INVITE")]
    [InlineData("OPTIONS")]
    public void NothingIsRetransmittedOverTcp(string method)
    {
        // SIPSorcery issue 370: retransmission depends on the transport the transaction actually uses, never a global flag.
        var harness = new TransactionHarness();
        SipTransactionLayer alice = harness.Layer(Alice, new RecordingUser());
        harness.Peer(Bob);

        SipRequest request = Request(SipMethod.Parse(method), "sip:bob@192.0.2.2;transport=tcp");
        ISipClientTransaction transaction = alice.SendRequest(request, null);
        harness.Clock.Advance(TimeSpan.FromSeconds(32));

        IReadOnlyList<Transport.SipLoopPacket> sent = harness.Sent(Alice, method + " ");
        Assert.Equal([0], Instants(sent));
        Assert.Equal(SipTransportProtocol.Tcp, sent[0].Protocol);
        Assert.Contains("Via: SIP/2.0/TCP 192.0.2.1:5060;branch=z9hG4bK", sent[0].Text);
        Assert.Equal(408, Final(transaction).StatusCode);
        Assert.Equal(SipTransportProtocol.Tcp, transaction.Transport!.Protocol);
    }

    [Fact]
    public void RetransmissionFollowsTheTransportActuallyUsedAfterTcpFallsBackToUdp()
    {
        // RFC 3261 section 18.1.1: a large request goes over TCP first; when TCP fails it goes over UDP, and the
        // transaction retransmits because the route it ended on is unreliable.
        var transport = new ScriptedTransport { SimulateTcpFallback = true };
        var clock = new TransactionClock();
        var layer = new SipTransactionLayer(transport, new FakeResolver(), new SipTransactionLayerOptions { TimeProvider = clock });
        layer.Start(new RecordingUser());

        ISipClientTransaction transaction = layer.SendRequest(Request(SipMethod.Invite), null);
        clock.Advance(TimeSpan.FromSeconds(2));

        Assert.StartsWith("(tcp refused) INVITE", transport.Sent[0].Text);
        Assert.Contains("Via: SIP/2.0/TCP 192.0.2.1:5060;", transport.Sent[0].Text);
        Assert.Contains("Via: SIP/2.0/UDP 192.0.2.1:5060;", transport.Sent[1].Text);
        Assert.Equal(4, transport.Sent.Count);
        Assert.All(transport.Sent.Skip(1), sent => Assert.Contains("Via: SIP/2.0/UDP", sent.Text));
        Assert.Equal(SipTransportProtocol.Udp, transaction.Transport!.Protocol);
    }

    [Fact]
    public void TimerDAbsorbsRetransmittedFinalsAndReAcknowledgesThem()
    {
        var harness = new TransactionHarness();
        SipTransactionLayer alice = harness.Layer(Alice, new RecordingUser());
        RawPeer bob = harness.Peer(Bob);

        ISipClientTransaction transaction = alice.SendRequest(Request(SipMethod.Invite), null);
        harness.Clock.Advance(TimeSpan.Zero);
        string busy = RawPeer.Respond(bob.Received[0], 486);
        bob.Reply(bob.Received[0], busy);
        harness.Clock.Advance(TimeSpan.Zero);
        Assert.Equal(486, Final(transaction).StatusCode);
        Assert.Equal(SipClientTransactionState.Completed, transaction.State);
        Assert.Single(bob.Requests("ACK"));

        bob.Reply(bob.Received[0], busy);
        harness.Clock.Advance(TimeSpan.FromSeconds(10));
        Assert.Equal(2, bob.Requests("ACK").Count());
        Assert.Equal([486], Drain(transaction).Select(r => r.StatusCode));
        Assert.Equal(1, alice.Statistics.RetransmissionsAbsorbed);

        harness.Clock.AdvanceTo(TimeSpan.FromSeconds(31.999));
        Assert.Equal(SipClientTransactionState.Completed, transaction.State);
        harness.Clock.AdvanceTo(TimeSpan.FromSeconds(32));
        Assert.Equal(SipClientTransactionState.Terminated, transaction.State);
        Assert.True(alice.TablesEmpty);
    }

    [Fact]
    public void TimerDIsZeroOverTcp()
    {
        var harness = new TransactionHarness();
        SipTransactionLayer alice = harness.Layer(Alice, new RecordingUser());
        RawPeer bob = harness.Peer(Bob);

        ISipClientTransaction transaction = alice.SendRequest(Request(SipMethod.Invite, "sip:bob@192.0.2.2;transport=tcp"), null);
        harness.Clock.Advance(TimeSpan.Zero);
        bob.Reply(bob.Received[0], RawPeer.Respond(bob.Received[0], 603));
        harness.Clock.Advance(TimeSpan.Zero);
        Assert.Equal(603, Final(transaction).StatusCode);
        Assert.Equal(SipClientTransactionState.Terminated, transaction.State);
        Assert.Single(bob.Requests("ACK"));
        Assert.True(alice.TablesEmpty);
    }

    [Fact]
    public void TimerKAbsorbsRetransmittedFinalsForT4()
    {
        var harness = new TransactionHarness();
        SipTransactionLayer alice = harness.Layer(Alice, new RecordingUser());
        RawPeer bob = harness.Peer(Bob);

        ISipClientTransaction transaction = alice.SendRequest(Request(SipMethod.Options), null);
        harness.Clock.Advance(TimeSpan.Zero);
        string ok = RawPeer.Respond(bob.Received[0], 200);
        bob.Reply(bob.Received[0], ok);
        harness.Clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(SipClientTransactionState.Completed, transaction.State);
        bob.Reply(bob.Received[0], ok);
        harness.Clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal([200], Drain(transaction).Select(r => r.StatusCode));
        Assert.Equal(1, alice.Statistics.RetransmissionsAbsorbed);

        // Retransmissions cease once Completed (pjsip TEST6).
        Assert.Single(harness.Sent(Alice, "OPTIONS "));
        harness.Clock.AdvanceTo(TimeSpan.FromSeconds(4.999));
        Assert.Equal(SipClientTransactionState.Completed, transaction.State);
        harness.Clock.AdvanceTo(TimeSpan.FromSeconds(5));
        Assert.Equal(SipClientTransactionState.Terminated, transaction.State);
        Assert.True(alice.TablesEmpty);
    }

    [Fact]
    public void TimerKIsZeroOverTcp()
    {
        var harness = new TransactionHarness();
        SipTransactionLayer alice = harness.Layer(Alice, new RecordingUser());
        RawPeer bob = harness.Peer(Bob);

        ISipClientTransaction transaction = alice.SendRequest(Request(SipMethod.Options, "sip:bob@192.0.2.2;transport=tcp"), null);
        harness.Clock.Advance(TimeSpan.Zero);
        bob.Reply(bob.Received[0], RawPeer.Respond(bob.Received[0], 200));
        harness.Clock.Advance(TimeSpan.Zero);
        Assert.Equal(SipClientTransactionState.Terminated, transaction.State);
        Assert.True(alice.TablesEmpty);
    }

    [Fact]
    public void TimerMKeepsAcceptedForRetransmittedAndForked2xx()
    {
        var harness = new TransactionHarness();
        var user = new RecordingUser();
        SipTransactionLayer alice = harness.Layer(Alice, user);
        RawPeer bob = harness.Peer(Bob);

        ISipClientTransaction transaction = alice.SendRequest(Request(SipMethod.Invite), null);
        harness.Clock.Advance(TimeSpan.Zero);
        RawReceived invite = bob.Received[0];
        string first = RawPeer.Respond(invite, 200, "fork1");
        bob.Reply(invite, first);
        harness.Clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(SipClientTransactionState.Accepted, transaction.State);
        Assert.Empty(bob.Requests("ACK"));   // the TU acknowledges a 2xx (RFC 6026 section 8.4)

        bob.Reply(invite, first);
        bob.Reply(invite, RawPeer.Respond(invite, 200, "fork2"));
        harness.Clock.Advance(TimeSpan.FromSeconds(1));
        harness.Clock.AdvanceTo(TimeSpan.FromSeconds(31.999));
        Assert.Equal(SipClientTransactionState.Accepted, transaction.State);
        harness.Clock.AdvanceTo(TimeSpan.FromSeconds(32));
        Assert.Equal(SipClientTransactionState.Terminated, transaction.State);

        List<SipResponse> responses = Drain(transaction);
        Assert.Equal(["fork1", "fork1", "fork2"], responses.Select(r => r.To.Tag));
        Assert.Equal("fork1", Final(transaction).To.Tag);
        Assert.Empty(harness.Sent(Alice, "INVITE ").Skip(1));   // no Timer A after the 2xx

        // After Timer M a 2xx matches no transaction and goes to the dialog layer (RFC 3261 section 13.2.2.4).
        bob.Reply(invite, first);
        harness.Clock.Advance(TimeSpan.Zero);
        Assert.Single(user.Unmatched);
        Assert.True(alice.TablesEmpty);
    }

    [Fact]
    public void TransportErrorsAreAbsorbedInAccepted()
    {
        var harness = new TransactionHarness();
        SipTransactionLayer alice = harness.Layer(Alice, new RecordingUser());
        RawPeer bob = harness.Peer(Bob);

        ISipClientTransaction transaction = alice.SendRequest(Request(SipMethod.Invite), null);
        harness.Clock.Advance(TimeSpan.Zero);
        bob.Reply(bob.Received[0], RawPeer.Respond(bob.Received[0], 200));
        harness.Clock.Advance(TimeSpan.Zero);
        var attempt = ((SipClientTransaction)transaction);
        harness.Network.FailSendsTo(Bob);
        harness.Clock.Advance(TimeSpan.FromSeconds(5));
        Assert.Equal(SipClientTransactionState.Accepted, attempt.State);
        Assert.Equal(200, Final(transaction).StatusCode);
    }
}
