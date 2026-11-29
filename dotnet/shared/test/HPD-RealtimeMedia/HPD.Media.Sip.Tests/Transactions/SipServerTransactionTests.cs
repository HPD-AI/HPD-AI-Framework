#nullable enable

using System.Net;
using HPD.Media.Diagnostics;
using static HPD.Media.Sip.Tests.Transactions.TransactionHarness;

namespace HPD.Media.Sip.Tests.Transactions;

/// <summary>
/// Server transactions against RFC 3261 figures 7 and 8 (Timers G, H, I, J) and RFC 6026 (Accepted, Timer L), and pjsip's
/// UAS checklist (<c>pjt/tsx_uas_test.c:33-89</c>, TEST1-TEST14), driven by a raw peer over the loop transport.
/// </summary>
public sealed class SipServerTransactionTests
{
    private const string Via = "SIP/2.0/UDP 192.0.2.1:5060;branch=z9hG4bKuas1;rport";

    private static (TransactionHarness Harness, SipTransactionLayer Bob, RecordingUser User, RawPeer Alice) Setup(SipTransactionLayerOptions? options = null)
    {
        var harness = new TransactionHarness();
        var user = new RecordingUser();
        SipTransactionLayer bob = harness.Layer(Bob, user, options);
        RawPeer alice = harness.Peer(Alice);
        return (harness, bob, user, alice);
    }

    [Fact]
    public void InviteGets100TryingBeforeTheTransactionUserSeesIt()
    {
        (TransactionHarness harness, _, RecordingUser user, RawPeer alice) = Setup();
        int responsesAtDelivery = -1;
        user.Handler = _ => responsesAtDelivery = harness.Sent(Bob, "SIP/2.0 100").Count;
        alice.Send(Bob, RawRequest("INVITE", Via, extra: "Timestamp: 54"));
        harness.Clock.Advance(TimeSpan.Zero);

        Assert.Equal(1, responsesAtDelivery);
        RawReceived trying = Assert.Single(alice.Responses);
        Assert.StartsWith("SIP/2.0 100 Trying", trying.Text);
        Assert.Null(trying.Response.To.Tag);
        Assert.Equal("54", trying.Response.Headers.Get("Timestamp"));
        Assert.Equal(SipServerTransactionState.Proceeding, user.Requests[0].State);
    }

    [Fact]
    public void TryingDelaySends100OnlyWhenTheTransactionUserIsSilent()
    {
        (TransactionHarness harness, _, RecordingUser user, RawPeer alice) = Setup(new SipTransactionLayerOptions { TryingDelay = TimeSpan.FromMilliseconds(200) });
        alice.Send(Bob, RawRequest("INVITE", Via, callId: "fast"));
        alice.Send(Bob, RawRequest("INVITE", "SIP/2.0/UDP 192.0.2.1:5060;branch=z9hG4bKslow", callId: "slow"));
        harness.Clock.Advance(TimeSpan.FromMilliseconds(100));
        Respond(user.Requests[0], 180);
        harness.Clock.Advance(TimeSpan.FromMilliseconds(100));

        Assert.Equal(["SIP/2.0 180 Ringing", "SIP/2.0 100 Trying"], alice.Responses.Select(r => r.StartLine));
        Assert.Equal(0.2, alice.Responses.Last().At.TotalSeconds);
        Assert.Contains("slow", alice.Responses.Last().Text);
    }

    [Fact]
    public void NonInviteNeverGets100FromTheStack()
    {
        (TransactionHarness harness, _, RecordingUser user, RawPeer alice) = Setup();
        alice.Send(Bob, RawRequest("OPTIONS", Via));
        harness.Clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Empty(alice.Responses);
        Assert.Equal(SipServerTransactionState.Trying, user.Requests[0].State);
    }

    [Fact]
    public void NonInviteFinalGoesBackToTheSourceAndJEndsTheTransaction()
    {
        // pjsip UAS TEST1/TEST2: the response goes to the right transport; Timer J over UDP.
        (TransactionHarness harness, SipTransactionLayer bob, RecordingUser user, RawPeer alice) = Setup();
        user.Handler = transaction => Respond(transaction, 200);
        alice.Send(Bob, RawRequest("OPTIONS", Via));
        harness.Clock.Advance(TimeSpan.Zero);

        RawReceived ok = Assert.Single(alice.Responses);
        Assert.StartsWith("SIP/2.0 200 OK", ok.Text);
        Assert.NotNull(ok.Response.To.Tag);
        Assert.Equal(SipServerTransactionState.Completed, user.Requests[0].State);
        harness.Clock.AdvanceTo(TimeSpan.FromSeconds(31.999));
        Assert.Equal(SipServerTransactionState.Completed, user.Requests[0].State);
        harness.Clock.AdvanceTo(TimeSpan.FromSeconds(32));
        Assert.Equal(SipServerTransactionState.Terminated, user.Requests[0].State);
        Assert.True(bob.TablesEmpty);
    }

    [Fact]
    public void NonInviteOverTcpEndsRightAfterTheFinal()
    {
        // pjsip UAS TEST1: "transaction is destroyed immediately after it sends final response when reliable transport is used".
        (TransactionHarness harness, SipTransactionLayer bob, RecordingUser user, RawPeer alice) = Setup();
        user.Handler = transaction => Respond(transaction, 404);
        alice.Send(Bob, RawRequest("OPTIONS", "SIP/2.0/TCP 192.0.2.1:5060;branch=z9hG4bKtcp"), SipTransportProtocol.Tcp);
        harness.Clock.Advance(TimeSpan.Zero);

        Assert.StartsWith("SIP/2.0 404", Assert.Single(alice.Responses).Text);
        Assert.Equal(SipServerTransactionState.Terminated, user.Requests[0].State);
        Assert.True(bob.TablesEmpty);
    }

    [Fact]
    public void NonInviteRetransmissionsGetTheLastResponseInEachState()
    {
        // pjsip UAS TEST3-TEST6.
        (TransactionHarness harness, _, RecordingUser user, RawPeer alice) = Setup();
        string request = RawRequest("MESSAGE", Via);
        alice.Send(Bob, request);
        harness.Clock.Advance(TimeSpan.Zero);
        alice.Send(Bob, request);
        harness.Clock.Advance(TimeSpan.Zero);
        Assert.Empty(alice.Responses);   // Trying: absorbed

        Respond(user.Requests[0], 180);
        Assert.Equal(SipServerTransactionState.Proceeding, user.Requests[0].State);
        alice.Send(Bob, request);
        harness.Clock.Advance(TimeSpan.Zero);
        Assert.Equal(["SIP/2.0 180 Ringing", "SIP/2.0 180 Ringing"], alice.Responses.Select(r => r.StartLine));

        Respond(user.Requests[0], 202);
        alice.Send(Bob, request);
        harness.Clock.Advance(TimeSpan.Zero);
        Assert.Equal(["SIP/2.0 180 Ringing", "SIP/2.0 180 Ringing", "SIP/2.0 202 Accepted", "SIP/2.0 202 Accepted"], alice.Responses.Select(r => r.StartLine));
        Assert.Single(user.Requests);
    }

    [Fact]
    public void NonInviteHandlerDeadlineAnswers500WithRetryAfter()
    {
        (TransactionHarness harness, SipTransactionLayer bob, RecordingUser user, RawPeer alice) = Setup();
        alice.Send(Bob, RawRequest("INFO", Via));
        harness.Clock.AdvanceTo(TimeSpan.FromSeconds(29.999));
        Assert.Empty(alice.Responses);
        harness.Clock.AdvanceTo(TimeSpan.FromSeconds(30));

        RawReceived busy = Assert.Single(alice.Responses);
        Assert.StartsWith("SIP/2.0 500", busy.Text);
        Assert.Equal("5", busy.Response.Headers.Get("Retry-After"));
        Assert.Equal(SipServerTransactionState.Completed, user.Requests[0].State);
        Assert.Throws<InvalidOperationException>(() => Respond(user.Requests[0], 200));
        Assert.Equal(1, bob.Statistics.GetTimeouts(SipTransactionTimer.HandlerDeadline));
    }

    [Fact]
    public void InviteRetransmissionGetsTheLastProvisionalWithoutReachingTheUser()
    {
        (TransactionHarness harness, _, RecordingUser user, RawPeer alice) = Setup();
        string invite = RawRequest("INVITE", Via);
        alice.Send(Bob, invite);
        harness.Clock.Advance(TimeSpan.Zero);
        alice.Send(Bob, invite);
        harness.Clock.Advance(TimeSpan.Zero);
        Respond(user.Requests[0], 180);
        alice.Send(Bob, invite);
        harness.Clock.Advance(TimeSpan.Zero);

        Assert.Equal(["SIP/2.0 100 Trying", "SIP/2.0 100 Trying", "SIP/2.0 180 Ringing", "SIP/2.0 180 Ringing"], alice.Responses.Select(r => r.StartLine));
        Assert.Single(user.Requests);
        Assert.Equal(alice.Responses.ElementAt(2).Response.To.Tag, alice.Responses.ElementAt(3).Response.To.Tag);
    }

    [Fact]
    public void RingingIsRefreshedEveryProvisionalRefreshInterval()
    {
        (TransactionHarness harness, _, RecordingUser user, RawPeer alice) = Setup();
        alice.Send(Bob, RawRequest("INVITE", Via));
        harness.Clock.Advance(TimeSpan.Zero);
        Respond(user.Requests[0], 180);
        harness.Clock.Advance(TimeSpan.FromMinutes(2.5));
        Assert.Equal([0.0, 0.0, 60.0, 120.0], alice.Responses.Select(r => r.At.TotalSeconds));
        Respond(user.Requests[0], 200);
        harness.Clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal(5, alice.Responses.Count());
    }

    [Fact]
    public void Non2xxFinalIsRetransmittedByTimerGUntilTimerH()
    {
        // pjsip UAS TEST7; RFC 3261 section 17.2.1: G starts at T1, doubles to T2; H at 64·T1.
        (TransactionHarness harness, SipTransactionLayer bob, RecordingUser user, RawPeer alice) = Setup();
        user.Handler = transaction => Respond(transaction, 486);
        alice.Send(Bob, RawRequest("INVITE", Via));
        harness.Clock.AdvanceTo(TimeSpan.FromSeconds(31.999));
        Assert.Empty(user.Failures);
        harness.Clock.AdvanceTo(TimeSpan.FromSeconds(32));

        double[] expected = [0, 0.5, 1.5, 3.5, 7.5, 11.5, 15.5, 19.5, 23.5, 27.5, 31.5];
        Assert.Equal(expected, alice.Responses.Where(r => r.StartLine.StartsWith("SIP/2.0 486", StringComparison.Ordinal)).Select(r => r.At.TotalSeconds));
        (ISipServerTransaction failed, SipServerTransactionFailure failure) = Assert.Single(user.Failures);
        Assert.Equal(SipServerTransactionFailure.AckTimeout, failure);
        Assert.Equal(SipServerTransactionState.Terminated, failed.State);
        Assert.Equal(1, bob.Statistics.GetTimeouts(SipTransactionTimer.H));
        Assert.True(bob.TablesEmpty);
    }

    [Fact]
    public void AckStopsTimerGAndTimerIEndsConfirmed()
    {
        // pjsip UAS TEST9: retransmission ceases on ACK; the transaction ends T4 later.
        (TransactionHarness harness, SipTransactionLayer bob, RecordingUser user, RawPeer alice) = Setup();
        user.Handler = transaction => Respond(transaction, 480);
        alice.Send(Bob, RawRequest("INVITE", Via));
        harness.Clock.AdvanceTo(TimeSpan.FromSeconds(1));
        string tag = alice.Responses.Last().Response.To.Tag!;
        string ack = RawRequest("ACK", Via, toTag: tag);
        alice.Send(Bob, ack);
        harness.Clock.Advance(TimeSpan.Zero);
        Assert.Equal(SipServerTransactionState.Confirmed, user.Requests[0].State);
        alice.Send(Bob, ack);
        harness.Clock.AdvanceTo(TimeSpan.FromSeconds(5.999));
        Assert.Equal(SipServerTransactionState.Confirmed, user.Requests[0].State);
        harness.Clock.AdvanceTo(TimeSpan.FromSeconds(6));
        Assert.Equal(SipServerTransactionState.Terminated, user.Requests[0].State);

        Assert.Equal(2, alice.Responses.Count(r => r.StartLine.StartsWith("SIP/2.0 480", StringComparison.Ordinal)));   // 0 and 0.5 s
        Assert.Empty(user.Acks);   // an ACK for a non-2xx never reaches the user
        Assert.Equal(1, bob.Statistics.AcksAbsorbed);
        Assert.True(bob.TablesEmpty);
    }

    [Fact]
    public void OverTcpThereIsNoTimerGAndTimerIIsZero()
    {
        (TransactionHarness harness, SipTransactionLayer bob, RecordingUser user, RawPeer alice) = Setup();
        const string tcpVia = "SIP/2.0/TCP 192.0.2.1:5060;branch=z9hG4bKtcpinv";
        user.Handler = transaction => Respond(transaction, 404);
        alice.Send(Bob, RawRequest("INVITE", tcpVia), SipTransportProtocol.Tcp);
        harness.Clock.Advance(TimeSpan.FromSeconds(10));
        Assert.Single(alice.Responses, r => r.StartLine.StartsWith("SIP/2.0 404", StringComparison.Ordinal));
        alice.Send(Bob, RawRequest("ACK", tcpVia, toTag: alice.Responses.Last().Response.To.Tag), SipTransportProtocol.Tcp);
        harness.Clock.Advance(TimeSpan.Zero);
        Assert.Equal(SipServerTransactionState.Terminated, user.Requests[0].State);
        Assert.True(bob.TablesEmpty);
    }

    [Fact]
    public void AckWithANewBranchIsAbsorbedThroughTheDialogIndex()
    {
        // Decision 18: some phones (Cisco) acknowledge a non-2xx with a new branch.
        (TransactionHarness harness, SipTransactionLayer bob, RecordingUser user, RawPeer alice) = Setup();
        user.Handler = transaction => Respond(transaction, 486);
        alice.Send(Bob, RawRequest("INVITE", Via));
        harness.Clock.Advance(TimeSpan.Zero);
        string tag = alice.Responses.Last().Response.To.Tag!;
        alice.Send(Bob, RawRequest("ACK", "SIP/2.0/UDP 192.0.2.1:5060;branch=z9hG4bKcisco-new", toTag: tag));
        harness.Clock.Advance(TimeSpan.FromSeconds(10));

        Assert.Equal(SipServerTransactionState.Terminated, user.Requests[0].State);
        Assert.Single(alice.Responses, r => r.StartLine.StartsWith("SIP/2.0 486", StringComparison.Ordinal));
        Assert.Equal(1, bob.Statistics.AcksAbsorbedByDialogIndex);
        Assert.Empty(user.Acks);
    }

    [Fact]
    public void AckWithANewBranchAndAnotherToTagIsNotAbsorbed()
    {
        (TransactionHarness harness, SipTransactionLayer bob, RecordingUser user, RawPeer alice) = Setup();
        user.TakeAcks = false;
        user.Handler = transaction => Respond(transaction, 486);
        alice.Send(Bob, RawRequest("INVITE", Via));
        harness.Clock.Advance(TimeSpan.Zero);
        alice.Send(Bob, RawRequest("ACK", "SIP/2.0/UDP 192.0.2.1:5060;branch=z9hG4bKcisco-new", toTag: "someone-else"));
        harness.Clock.Advance(TimeSpan.FromSeconds(2));

        Assert.Equal(SipServerTransactionState.Completed, user.Requests[0].State);
        Assert.Equal(3, alice.Responses.Count(r => r.StartLine.StartsWith("SIP/2.0 486", StringComparison.Ordinal)));
        (SipRequest _, ISipServerTransaction? invite) = Assert.Single(user.Acks);
        Assert.Null(invite);
        Assert.Equal(1, bob.Statistics.UnmatchedAcks);
    }

    [Fact]
    public void AcceptedAbsorbsRetransmissionsPassesAcksUpAndEndsAtTimerL()
    {
        // RFC 6026 section 8.7; pjsip UAS TEST8 differs (pjsip retransmits 2xx in the transaction).
        (TransactionHarness harness, SipTransactionLayer bob, RecordingUser user, RawPeer alice) = Setup();
        user.Handler = transaction => Respond(transaction, 200);
        string invite = RawRequest("INVITE", Via);
        alice.Send(Bob, invite);
        harness.Clock.Advance(TimeSpan.FromSeconds(1));
        ISipServerTransaction transaction = user.Requests[0];
        Assert.Equal(SipServerTransactionState.Accepted, transaction.State);
        Assert.Single(alice.Responses, r => r.StartLine.StartsWith("SIP/2.0 200", StringComparison.Ordinal));   // the stack sends a 2xx once

        alice.Send(Bob, invite);
        harness.Clock.Advance(TimeSpan.Zero);
        Assert.Single(alice.Responses, r => r.StartLine.StartsWith("SIP/2.0 200", StringComparison.Ordinal));

        transaction.ResendFinalResponseAsync(default).AsTask().GetAwaiter().GetResult();
        harness.Clock.Advance(TimeSpan.Zero);
        Assert.Equal(2, alice.Responses.Count(r => r.StartLine.StartsWith("SIP/2.0 200", StringComparison.Ordinal)));

        string tag = alice.Responses.Last().Response.To.Tag!;
        alice.Send(Bob, RawRequest("ACK", "SIP/2.0/UDP 192.0.2.1:5060;branch=z9hG4bKack2xx", toTag: tag));
        harness.Clock.Advance(TimeSpan.Zero);
        (SipRequest ack, ISipServerTransaction? matched) = Assert.Single(user.Acks);
        Assert.Same(transaction, matched);
        Assert.Equal(SipMethod.Ack, ack.Method);

        harness.Clock.AdvanceTo(TimeSpan.FromSeconds(31.999));
        Assert.Equal(SipServerTransactionState.Accepted, transaction.State);
        harness.Clock.AdvanceTo(TimeSpan.FromSeconds(32));
        Assert.Equal(SipServerTransactionState.Terminated, transaction.State);
        Assert.True(bob.TablesEmpty);

        // After Timer L the ACK still reaches the user, without a transaction.
        alice.Send(Bob, RawRequest("ACK", "SIP/2.0/UDP 192.0.2.1:5060;branch=z9hG4bKack2xx", toTag: tag));
        harness.Clock.Advance(TimeSpan.Zero);
        Assert.Null(user.Acks[1].Invite);
        transaction.ResendFinalResponseAsync(default).AsTask().GetAwaiter().GetResult();
        Assert.Equal(2, alice.Responses.Count(r => r.StartLine.StartsWith("SIP/2.0 200", StringComparison.Ordinal)));
    }

    [Fact]
    public void FinalResponsesCannotBeSentTwice()
    {
        (TransactionHarness harness, _, RecordingUser user, RawPeer alice) = Setup();
        alice.Send(Bob, RawRequest("INVITE", Via));
        harness.Clock.Advance(TimeSpan.Zero);
        ISipServerTransaction transaction = user.Requests[0];
        Respond(transaction, 200);
        Respond(transaction, 200);   // the session layer may send another 2xx in Accepted
        Assert.Throws<InvalidOperationException>(() => Respond(transaction, 500));
        Assert.Throws<InvalidOperationException>(() => Respond(transaction, 180));
        SipResponse wrong = SipResponse.Create(TransactionHarness.Request(SipMethod.Invite, cseq: 9), 200);
        Assert.Throws<ArgumentException>(() => transaction.SendResponseAsync(wrong, default).AsTask().GetAwaiter().GetResult());
    }

    [Fact]
    public void MergedRequestGets482()
    {
        // RFC 3261 section 8.2.2.2: a forking proxy delivers the same INVITE twice along two paths.
        (TransactionHarness harness, SipTransactionLayer bob, RecordingUser user, RawPeer alice) = Setup();
        alice.Send(Bob, RawRequest("INVITE", "SIP/2.0/UDP 192.0.2.50:5060;branch=z9hG4bKpath1", callId: "fork@x"));
        alice.Send(Bob, RawRequest("INVITE", "SIP/2.0/UDP 192.0.2.51:5060;branch=z9hG4bKpath2", callId: "fork@x"));
        harness.Clock.Advance(TimeSpan.Zero);

        Assert.Single(user.Requests);
        RawReceived loop = Assert.Single(alice.Responses, r => r.StartLine.StartsWith("SIP/2.0 482", StringComparison.Ordinal));
        Assert.Contains("branch=z9hG4bKpath2", loop.Text);
        Assert.NotNull(loop.Response.To.Tag);
        Assert.Equal(1, bob.Statistics.MergedRequests);

        // A request with a To tag is in a dialog and never merged.
        alice.Send(Bob, RawRequest("INVITE", "SIP/2.0/UDP 192.0.2.52:5060;branch=z9hG4bKpath3", callId: "fork@x", toTag: "dlg"));
        harness.Clock.Advance(TimeSpan.Zero);
        Assert.Equal(2, user.Requests.Count);
    }

    [Fact]
    public void CancelGets200ThenTheInviteGets487AndTheTokenFires()
    {
        (TransactionHarness harness, SipTransactionLayer bob, RecordingUser user, RawPeer alice) = Setup();
        alice.Send(Bob, RawRequest("INVITE", Via));
        harness.Clock.Advance(TimeSpan.Zero);
        ISipServerTransaction invite = user.Requests[0];
        Respond(invite, 180);
        bool fired = false;
        invite.Cancelled.Register(() => fired = invite.State == SipServerTransactionState.Completed);

        string cancel = RawRequest("CANCEL", Via, cseqMethod: "CANCEL");
        alice.Send(Bob, cancel);
        harness.Clock.Advance(TimeSpan.Zero);

        Assert.Equal(["SIP/2.0 100 Trying", "SIP/2.0 180 Ringing", "SIP/2.0 200 OK", "SIP/2.0 487 Request Terminated"], alice.Responses.Select(r => r.StartLine));
        Assert.Contains("CSeq: 1 CANCEL", alice.Responses.ElementAt(2).Text);
        Assert.Equal(alice.Responses.ElementAt(1).Response.To.Tag, alice.Responses.ElementAt(3).Response.To.Tag);
        Assert.True(fired);
        Assert.True(invite.Cancelled.IsCancellationRequested);
        Assert.Single(user.Requests);   // the CANCEL is handled below the user
        Assert.Throws<InvalidOperationException>(() => Respond(invite, 200));
        Assert.Equal(1, bob.Statistics.CancelsMatched);

        // A retransmitted CANCEL gets its 200 again.
        alice.Send(Bob, cancel);
        harness.Clock.Advance(TimeSpan.Zero);
        Assert.Equal("SIP/2.0 200 OK", alice.Responses.Last().StartLine);
    }

    [Fact]
    public void CancelWithoutAnInviteGets481()
    {
        (TransactionHarness harness, SipTransactionLayer bob, _, RawPeer alice) = Setup();
        alice.Send(Bob, RawRequest("CANCEL", Via, cseqMethod: "CANCEL"));
        harness.Clock.Advance(TimeSpan.Zero);
        Assert.StartsWith("SIP/2.0 481", Assert.Single(alice.Responses).Text);
        Assert.Equal(1, bob.Statistics.CancelsUnmatched);
        Assert.True(bob.TablesEmpty);
    }

    [Fact]
    public void CancelAfterThe2xxGets200Only()
    {
        (TransactionHarness harness, _, RecordingUser user, RawPeer alice) = Setup();
        user.Handler = transaction => Respond(transaction, 200);
        alice.Send(Bob, RawRequest("INVITE", Via));
        harness.Clock.Advance(TimeSpan.Zero);
        alice.Send(Bob, RawRequest("CANCEL", Via, cseqMethod: "CANCEL"));
        harness.Clock.Advance(TimeSpan.Zero);

        Assert.Equal(["SIP/2.0 100 Trying", "SIP/2.0 200 OK", "SIP/2.0 200 OK"], alice.Responses.Select(r => r.StartLine));
        Assert.False(user.Requests[0].Cancelled.IsCancellationRequested);
        Assert.Equal(SipServerTransactionState.Accepted, user.Requests[0].State);
    }

    [Fact]
    public void Rfc2543InviteAckAndCancelMatchWithoutABranch()
    {
        // RFC 3261 section 17.2.3 fallback (decision 17); RFC 4475 3.4.1 inv2543 has no branch.
        (TransactionHarness harness, SipTransactionLayer bob, RecordingUser user, RawPeer alice) = Setup();
        const string oldVia = "SIP/2.0/UDP 192.0.2.1:5060";
        string invite = RawRequest("INVITE", oldVia, callId: "old@x");
        alice.Send(Bob, invite);
        alice.Send(Bob, invite);
        harness.Clock.Advance(TimeSpan.Zero);
        Assert.Single(user.Requests);
        Assert.Equal(2, alice.Responses.Count(r => r.StartLine == "SIP/2.0 100 Trying"));

        alice.Send(Bob, RawRequest("CANCEL", oldVia, callId: "old@x", cseqMethod: "CANCEL"));
        harness.Clock.Advance(TimeSpan.Zero);
        Assert.Equal("SIP/2.0 487 Request Terminated", alice.Responses.Last().StartLine);
        string tag = alice.Responses.Last().Response.To.Tag!;

        alice.Send(Bob, RawRequest("ACK", oldVia, callId: "old@x", toTag: tag));
        harness.Clock.Advance(TimeSpan.Zero);
        Assert.Equal(SipServerTransactionState.Confirmed, user.Requests[0].State);
        Assert.Equal(1, bob.Statistics.AcksAbsorbed);

        // Another Request-URI is another transaction.
        alice.Send(Bob, RawRequest("OPTIONS", oldVia, callId: "old@x", cseq: 2, requestUri: "sip:carol@192.0.2.2"));
        alice.Send(Bob, RawRequest("OPTIONS", oldVia, callId: "old@x", cseq: 2, requestUri: "sip:carol@192.0.2.2"));
        harness.Clock.Advance(TimeSpan.Zero);
        Assert.Equal(2, user.Requests.Count);
    }

    [Fact]
    public void BareMagicCookieBranchGets400()
    {
        // RFC 4475 section 3.2.1; decision 17.
        (TransactionHarness harness, SipTransactionLayer bob, RecordingUser user, RawPeer alice) = Setup();
        alice.Send(Bob, RawRequest("OPTIONS", "SIP/2.0/UDP 192.0.2.1:5060;branch=z9hG4bK"));
        harness.Clock.Advance(TimeSpan.Zero);
        Assert.StartsWith("SIP/2.0 400", Assert.Single(alice.Responses).Text);
        Assert.Empty(user.Requests);
        Assert.Equal(1, bob.Statistics.ParseFailures);
    }

    [Fact]
    public void SameBranchWithAnotherCSeqGets400WithWarning()
    {
        // pj/sip_transaction.c:986-1016.
        (TransactionHarness harness, _, RecordingUser user, RawPeer alice) = Setup();
        alice.Send(Bob, RawRequest("OPTIONS", Via, cseq: 1));
        alice.Send(Bob, RawRequest("OPTIONS", Via, cseq: 2));
        harness.Clock.Advance(TimeSpan.Zero);
        RawReceived bad = Assert.Single(alice.Responses);
        Assert.StartsWith("SIP/2.0 400", bad.Text);
        Assert.Contains("Retransmission with different CSeq", bad.Text);
        Assert.Single(user.Requests);
    }

    [Fact]
    public void ResponsesToRportGoBackToTheSourcePortWithReceivedAndRport()
    {
        // RFC 3581 section 4: the Via says 5099 but the request came from 5060.
        (TransactionHarness harness, _, RecordingUser user, RawPeer alice) = Setup();
        RawPeer other = harness.Peer(new IPEndPoint(IPAddress.Parse("192.0.2.1"), 5099));
        user.Handler = transaction => Respond(transaction, 200);
        alice.Send(Bob, RawRequest("OPTIONS", "SIP/2.0/UDP 10.0.0.7:5099;branch=z9hG4bKnat;rport"));
        harness.Clock.Advance(TimeSpan.Zero);

        RawReceived ok = Assert.Single(alice.Responses);
        Assert.Empty(other.Received);
        SipVia via = ok.Response.TopVia!;
        Assert.Equal("192.0.2.1", via.Received);
        Assert.Equal(5060, via.Rport);
        Assert.Equal("10.0.0.7", via.Host);
    }

    [Fact]
    public void ResponsesWithoutRportGoToTheSourceAddressAndTheSentByPort()
    {
        // RFC 3261 section 18.2.2: received (the source address) and the sent-by port.
        (TransactionHarness harness, _, RecordingUser user, RawPeer alice) = Setup();
        RawPeer other = harness.Peer(new IPEndPoint(IPAddress.Parse("192.0.2.1"), 5099));
        user.Handler = transaction => Respond(transaction, 200);
        alice.Send(Bob, RawRequest("OPTIONS", "SIP/2.0/UDP alice.example.com:5099;branch=z9hG4bKnorport"));
        harness.Clock.Advance(TimeSpan.Zero);

        Assert.Empty(alice.Responses);
        RawReceived ok = Assert.Single(other.Received);
        Assert.Equal("192.0.2.1", ok.Response.TopVia!.Received);
        Assert.False(ok.Response.TopVia!.HasRport);
    }

    [Fact]
    public void ResponsesGoToMaddr()
    {
        (TransactionHarness harness, _, RecordingUser user, RawPeer alice) = Setup();
        RawPeer maddr = harness.Peer(new IPEndPoint(IPAddress.Parse("192.0.2.77"), 5070));
        user.Handler = transaction => Respond(transaction, 200);
        alice.Send(Bob, RawRequest("OPTIONS", "SIP/2.0/UDP 192.0.2.1:5070;branch=z9hG4bKmaddr;maddr=192.0.2.77"));
        harness.Clock.Advance(TimeSpan.Zero);
        Assert.Empty(alice.Responses);
        Assert.Single(maddr.Received);
    }

    [Fact]
    public void NoReceivedWhenTheSentByIsTheSource()
    {
        (TransactionHarness harness, _, RecordingUser user, RawPeer alice) = Setup();
        user.Handler = transaction => Respond(transaction, 200);
        alice.Send(Bob, RawRequest("OPTIONS", "SIP/2.0/UDP 192.0.2.1:5060;branch=z9hG4bKsame"));
        harness.Clock.Advance(TimeSpan.Zero);
        Assert.Null(Assert.Single(alice.Responses).Response.TopVia!.Received);
    }

    [Fact]
    public void ReliableResponsesFallBackToANewConnectionToTheSentByPort()
    {
        // pjsip UAS TEST14 and RFC 3261 section 18.2.2: the request's connection is gone; the response goes to the
        // source address and the sent-by port over a new connection.
        (TransactionHarness harness, _, RecordingUser user, RawPeer alice) = Setup();
        RawPeer listener = harness.Peer(new IPEndPoint(IPAddress.Parse("192.0.2.1"), 5070), SipTransportProtocol.Tcp);
        alice.Send(Bob, RawRequest("INVITE", "SIP/2.0/TCP 192.0.2.1:5070;branch=z9hG4bKtcpfb"), SipTransportProtocol.Tcp);
        harness.Clock.Advance(TimeSpan.Zero);
        harness.Network.FailSendsTo(Alice, Diagnostics.SipTransportError.ConnectionLost);
        Respond(user.Requests[0], 180);
        Respond(user.Requests[0], 200);
        harness.Clock.Advance(TimeSpan.Zero);

        Assert.Equal(["SIP/2.0 180 Ringing", "SIP/2.0 200 OK"], listener.Received.Select(r => r.StartLine));
        Assert.Empty(user.Failures);
    }

    [Fact]
    public void AResponseThatCannotBeSentIsReportedAndTheStateIsKept()
    {
        // pjsip UAS TEST11-TEST13; RFC 6026 section 8.8.
        (TransactionHarness harness, _, RecordingUser user, RawPeer alice) = Setup();
        alice.Send(Bob, RawRequest("INVITE", Via));
        harness.Clock.Advance(TimeSpan.Zero);
        harness.Network.FailSendsTo(Alice, Diagnostics.SipTransportError.SendFailed);
        Respond(user.Requests[0], 180);
        Assert.Empty(user.Failures);   // a lost provisional is not a failure; the INVITE waits for its answer
        Respond(user.Requests[0], 486);
        (_, SipServerTransactionFailure failure) = Assert.Single(user.Failures);
        Assert.Equal(SipServerTransactionFailure.TransportError, failure);
        Assert.Equal(SipServerTransactionState.Completed, user.Requests[0].State);

        harness.Network.ClearFailure(Alice);
        harness.Clock.Advance(TimeSpan.FromSeconds(1));
        Assert.Contains(alice.Responses, r => r.StartLine.StartsWith("SIP/2.0 486", StringComparison.Ordinal));   // Timer G recovers
    }

    [Fact]
    public void TheServerTransactionLimitAnswers503WithRetryAfter()
    {
        (TransactionHarness harness, SipTransactionLayer bob, RecordingUser user, RawPeer alice) = Setup(new SipTransactionLayerOptions { MaxServerTransactions = 1 });
        alice.Send(Bob, RawRequest("OPTIONS", Via, callId: "a"));
        alice.Send(Bob, RawRequest("OPTIONS", "SIP/2.0/UDP 192.0.2.1:5060;branch=z9hG4bKsecond", callId: "b"));
        harness.Clock.Advance(TimeSpan.Zero);
        Assert.Single(user.Requests);
        RawReceived busy = Assert.Single(alice.Responses);
        Assert.StartsWith("SIP/2.0 503", busy.Text);
        Assert.InRange(int.Parse(busy.Response.Headers.Get("Retry-After")!), 5, 15);
        Assert.Equal(1, bob.Statistics.LimitRejections);
    }

    [Fact]
    public void StatelessResponsesPassTheRateLimitFilter()
    {
        var seen = new List<int>();
        (TransactionHarness harness, SipTransactionLayer bob, _, RawPeer alice) = Setup(new SipTransactionLayerOptions
        {
            StatelessResponseFilter = (source, status) =>
            {
                seen.Add(status);
                return false;
            }
        });
        alice.Send(Bob, RawRequest("CANCEL", Via, cseqMethod: "CANCEL"));
        alice.Send(Bob, "INVITE sip:bob@192.0.2.2 SIP/2.0\r\nVia: " + Via + "\r\nFrom: <sip:a@b>;tag=1\r\nCall-ID: x\r\nCSeq: 1 INVITE\r\nContent-Length: 0\r\n\r\n");
        harness.Clock.Advance(TimeSpan.Zero);
        Assert.Empty(alice.Responses);
        Assert.Equal([481, 400], seen);
        Assert.Equal(2, bob.Statistics.StatelessResponsesSuppressed);
    }

    [Fact]
    public void ServerHeaderIsAddedToGeneratedResponses()
    {
        (TransactionHarness harness, _, _, RawPeer alice) = Setup(new SipTransactionLayerOptions { UserAgent = "HPD-Test" });
        alice.Send(Bob, RawRequest("INVITE", Via));
        alice.Send(Bob, RawRequest("CANCEL", "SIP/2.0/UDP 192.0.2.1:5060;branch=z9hG4bKnone", callId: "none", cseqMethod: "CANCEL"));
        harness.Clock.Advance(TimeSpan.Zero);
        Assert.All(alice.Responses, response => Assert.Equal("HPD-Test", response.Response.Headers.Get("Server")));
    }

    [Fact]
    public void AckIsNeverAnswered()
    {
        (TransactionHarness harness, _, RecordingUser user, RawPeer alice) = Setup();
        user.TakeAcks = false;
        alice.Send(Bob, RawRequest("ACK", "SIP/2.0/UDP 192.0.2.1:5060;branch=z9hG4bKstray", toTag: "x"));
        alice.Send(Bob, "ACK sip:bob@192.0.2.2 SIP/2.0\r\nVia: " + Via + "\r\nCall-ID: x\r\nCSeq: 1 ACK\r\nContent-Length: 0\r\n\r\n");
        harness.Clock.Advance(TimeSpan.Zero);
        Assert.Empty(alice.Responses);
    }
}
