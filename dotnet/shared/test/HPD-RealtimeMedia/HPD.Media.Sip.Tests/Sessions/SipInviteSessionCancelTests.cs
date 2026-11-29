#nullable enable

namespace HPD.Media.Sip.Tests.Sessions.Invite;

/// <summary>
/// CANCEL and its races (design 8.3, 8.4, 13.3; decision 37): CANCEL held until the first provisional, no CANCEL after a
/// final, CANCEL after 1xx, a 2xx crossing the CANCEL (ACK + BYE), Reason, the 487 that never arrives, a peer CANCEL
/// after our 2xx, and the user agent server's view of a peer CANCEL.
/// </summary>
public sealed class SipInviteSessionCancelTests
{
    [Fact]
    public async Task CANCEL_before_any_provisional_is_held_until_the_180()
    {
        await using var h = new SessionHarness();
        SessionNode alice = h.Alice();
        ScriptedPeer peer = h.Peer();
        var aliceSdp = new TestDescriptions("alice");
        SipInviteSession caller = h.Call(alice, peer.Uri(), aliceSdp);
        Task<SipInviteOutcome> invite = caller.InviteAsync().AsTask();
        await h.RunUntilAsync(() => peer.Requests("INVITE").Count > 0);
        await h.RunAsync(caller.CancelAsync(new SipReason("SIP", 487, "Ring timeout")).AsTask());
        await h.RunAsync(TimeSpan.FromSeconds(1));
        Assert.Empty(peer.Requests("CANCEL"));

        ScriptedPeer.Received request = peer.Requests("INVITE")[0];
        peer.Send(request, peer.Respond(request, 180));
        await h.RunUntilAsync(() => peer.Requests("CANCEL").Count > 0);
        SipRequest cancel = peer.Requests("CANCEL")[0].Request;
        Assert.Equal(request.Request.CSeq.Number, cancel.CSeq.Number);
        Assert.Equal(request.Request.TopVia!.Branch, cancel.TopVia!.Branch);
        Assert.Null(cancel.To.Tag);
        Assert.Equal("SIP;cause=487;text=\"Ring timeout\"", cancel.Headers.Get(SipHeaderNames.Reason));
        Assert.Null(cancel.Headers.Get(SipHeaderNames.Authorization));

        peer.Send(peer.Requests("CANCEL")[0], peer.Respond(peer.Requests("CANCEL")[0], 200, toTag: null));
        peer.Send(request, peer.Respond(request, 487));
        SipInviteOutcome outcome = await h.RunAsync(invite);
        Assert.Equal(SipInviteOutcomeKind.Cancelled, outcome.Kind);
        Assert.Equal(SipSessionEndCause.LocalCancel, caller.Termination!.Cause);
        Assert.Equal(487, caller.Termination.Reason!.Cause);
        Assert.Equal("offer-failed InitialInvite 487", aliceSdp.Log[^1]);
        Assert.Empty(peer.Requests("BYE"));
    }

    [Fact]
    public async Task Peer_CANCEL_Reason_reaches_the_user_agent_server_session_and_the_incoming_INVITE()
    {
        // RFC 3326: the caller says why it gave up ("call completed elsewhere", RFC 3326 section 2 example).
        await using var h = new SessionHarness();
        SessionNode alice = h.Alice();
        SessionNode bob = h.Bob();
        SipInviteSession caller = h.Call(alice, bob.Uri("bob"), new TestDescriptions("alice"));
        Task<SipInviteOutcome> invite = caller.InviteAsync().AsTask();
        await h.RunUntilAsync(() => bob.PendingInvites > 0);
        SipIncomingInvite incoming = bob.TakeInvite();
        SipInviteSession callee = h.Answer(incoming, new TestDescriptions("bob"));
        var calleeEvents = new EventRecorder(callee);
        await h.RunAsync(callee.SendProvisionalAsync(180).AsTask());
        await h.RunUntilAsync(() => caller.State == SipInviteSessionState.Early);
        Assert.Null(incoming.CancelRequest);

        await h.RunAsync(caller.CancelAsync(new SipReason("SIP", 200, "Call completed elsewhere")).AsTask());
        await h.RunUntilAsync(() => callee.State == SipInviteSessionState.Terminated && invite.IsCompleted);
        await h.RunAsync(calleeEvents.Completion);

        SipSessionTermination end = callee.Termination!;
        Assert.Equal(SipSessionEndCause.RemoteCancel, end.Cause);
        Assert.Equal(SipSessionEndedBy.Remote, end.EndedBy);
        Assert.Equal(487, end.StatusCode);
        Assert.Equal(new SipReason("SIP", 200, "Call completed elsewhere"), end.Reason);
        Assert.Equal(SipMethod.Cancel, end.Request!.Method);
        Assert.Equal(end, calleeEvents.Terminated);
        Assert.True(incoming.Cancelled.IsCancellationRequested);
        Assert.Same(end.Request, incoming.CancelRequest);
        Assert.Equal(SipInviteOutcomeKind.Cancelled, (await invite).Kind);
        h.AssertNoFaults();
    }

    [Fact]
    public async Task Peer_CANCEL_without_Reason_leaves_the_termination_Reason_empty()
    {
        await using var h = new SessionHarness();
        SessionNode alice = h.Alice();
        SessionNode bob = h.Bob();
        SipInviteSession caller = h.Call(alice, bob.Uri("bob"), new TestDescriptions("alice"));
        Task<SipInviteOutcome> invite = caller.InviteAsync().AsTask();
        await h.RunUntilAsync(() => bob.PendingInvites > 0);
        SipInviteSession callee = h.Answer(bob.TakeInvite(), new TestDescriptions("bob"));
        await h.RunAsync(callee.SendProvisionalAsync(180).AsTask());
        await h.RunUntilAsync(() => caller.State == SipInviteSessionState.Early);
        await h.RunAsync(caller.CancelAsync().AsTask());
        await h.RunUntilAsync(() => callee.State == SipInviteSessionState.Terminated && invite.IsCompleted);

        Assert.Equal(SipSessionEndCause.RemoteCancel, callee.Termination!.Cause);
        Assert.Null(callee.Termination.Reason);
        Assert.Equal(SipMethod.Cancel, callee.Termination.Request!.Method);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Peer_CANCEL_during_a_slow_answer_gets_200_at_once_and_the_INVITE_never_gets_a_2xx(bool handlerIgnoresToken)
    {
        // Design 7.6 and 11: a slow description handler holds its dialog's executor. The CANCEL and the INVITE's
        // retransmissions are the transaction layer's business, so neither waits for it.
        await using var h = new SessionHarness();
        ScriptedPeer peer = h.Peer();
        SessionNode bob = h.Bob();
        const string callId = "slow-answer@192.0.2.9";
        string invite = SipInviteSessionCallTests.RawInvite(peer, callId, TestDescriptions.Sdp("peer", 1));
        peer.Send(SessionHarness.BobEndPoint, invite);
        await h.RunUntilAsync(() => bob.PendingInvites > 0);
        var bobSdp = new TestDescriptions("bob") { GateIgnoresCancellation = handlerIgnoresToken };
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bobSdp.AnswerGate = () => release.Task;
        SipInviteSession callee = h.Answer(bob.TakeInvite(), bobSdp);
        Task accept = callee.AcceptAsync().AsTask();
        await h.RunAsync(TimeSpan.FromMilliseconds(300));
        Assert.False(accept.IsCompleted);
        Assert.Single(peer.Responses(100));

        // A retransmitted INVITE is answered from the transaction (its last response again), not lost behind the handler.
        peer.Send(SessionHarness.BobEndPoint, invite);
        await h.RunUntilAsync(() => peer.Responses(100).Count == 2, TimeSpan.FromSeconds(1));

        TimeSpan cancelSent = h.Clock.Elapsed;
        peer.Send(SessionHarness.BobEndPoint, Cancel(invite));
        await h.RunUntilAsync(() => peer.Responses(487).Count > 0 && peer.Responses(200).Count > 0, TimeSpan.FromSeconds(1));
        ScriptedPeer.Received ok = Assert.Single(peer.Responses(200));
        Assert.Equal(SipMethod.Cancel, ok.Response.CSeq.Method);

        // One network hop each way (5 ms): the 200 and the 487 did not wait for the handler.
        Assert.True(ok.At - cancelSent <= TimeSpan.FromMilliseconds(10), $"The CANCEL's 200 took {ok.At - cancelSent}.");
        Assert.True(peer.Responses(487)[0].At - cancelSent <= TimeSpan.FromMilliseconds(10));

        release.TrySetResult();
        SipSessionException ended = await Assert.ThrowsAsync<SipSessionException>(() => h.RunAsync(accept));
        Assert.Equal(SipSessionEndCause.RemoteCancel, ended.Termination.Cause);
        await h.RunAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(SipInviteSessionState.Terminated, callee.State);
        Assert.Equal(SipSessionEndCause.RemoteCancel, callee.Termination!.Cause);
        Assert.DoesNotContain(peer.All, r => r.Message is SipResponse { IsSuccess: true } response && response.CSeq.Method == SipMethod.Invite);
        if (handlerIgnoresToken)
        {
            // The handler answered after the CANCEL: that answer never went out and is released once.
            Assert.Same(Assert.Single(bobSdp.Answered).Context, Assert.Single(bobSdp.Discarded));
        }
        else
        {
            // The handler's token fired with the CANCEL: the answer was abandoned, so there is nothing to release.
            Assert.Empty(bobSdp.Answered);
            Assert.Empty(bobSdp.Discarded);
        }

        h.AssertNoFaults();
    }

    [Fact]
    public async Task Peer_BYE_in_the_early_dialog_during_a_slow_answer_is_answered_and_ends_the_session()
    {
        // A BYE that arrives while the handler holds the executor waits in the dialog's queue: it is not lost, it is
        // answered once the executor is free, and the INVITE gets 487, never a 2xx after the BYE (RFC 3261 section 15.1.2),
        // even from a handler that ignores its token.
        await using var h = new SessionHarness();
        ScriptedPeer peer = h.Peer();
        SessionNode bob = h.Bob();
        const string callId = "slow-answer-bye@192.0.2.9";
        string invite = SipInviteSessionCallTests.RawInvite(peer, callId, TestDescriptions.Sdp("peer", 1));
        peer.Send(SessionHarness.BobEndPoint, invite);
        await h.RunUntilAsync(() => bob.PendingInvites > 0);
        var bobSdp = new TestDescriptions("bob") { GateIgnoresCancellation = true };
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        SipInviteSession callee = h.Answer(bob.TakeInvite(), bobSdp);
        await h.RunAsync(callee.SendProvisionalAsync(180).AsTask());
        await h.RunUntilAsync(() => peer.Responses(180).Count > 0);
        string tag = peer.Responses(180)[0].Response.To.Tag!;
        bobSdp.AnswerGate = () => release.Task;
        Task accept = callee.AcceptAsync().AsTask();
        await h.RunAsync(TimeSpan.FromMilliseconds(300));

        peer.Send(SessionHarness.BobEndPoint, SipInviteSessionCallTests.RawInDialog(peer, "BYE", 2, callId, tag));
        await h.RunAsync(TimeSpan.FromMilliseconds(300));
        Assert.False(accept.IsCompleted);

        release.TrySetResult();
        await h.RunUntilAsync(() => callee.State == SipInviteSessionState.Terminated, TimeSpan.FromSeconds(5));
        await h.RunAsync(TimeSpan.FromSeconds(1));

        Assert.Contains(peer.All, r => r.Message is SipResponse { StatusCode: 200 } response && response.CSeq.Method == SipMethod.Bye);
        Assert.Equal(SipSessionEndCause.RemoteBye, callee.Termination!.Cause);
        Assert.Contains(peer.All, r => r.Message is SipResponse { StatusCode: 487 } response && response.CSeq.Method == SipMethod.Invite);
        Assert.DoesNotContain(peer.All, r => r.Message is SipResponse { IsSuccess: true } response && response.CSeq.Method == SipMethod.Invite);
        await Assert.ThrowsAsync<SipSessionException>(() => accept);
        Assert.Equal(SipOfferKind.InitialInvite, Assert.Single(bobSdp.Discarded).Kind);
        h.AssertNoFaults();
    }

    /// <summary>The CANCEL of a raw INVITE: same Request-URI, top Via, From, To, Call-ID, and CSeq number (RFC 3261 section 9.1).</summary>
    private static string Cancel(string inviteText)
    {
        var invite = (SipRequest)SipMessageParser.Parse(System.Text.Encoding.UTF8.GetBytes(inviteText), SipParseMode.Datagram).Message!;
        var cancel = SipRequest.Create(SipMethod.Cancel, invite.RequestUri, invite.From, invite.To, invite.CallId, new SipCSeq(invite.CSeq.Number, SipMethod.Cancel));
        cancel.Headers.Insert(0, SipHeaderNames.Via, invite.Headers.Get(SipHeaderNames.Via)!);
        cancel.Headers.Set(SipHeaderNames.MaxForwards, "70");
        return cancel.ToString();
    }

    [Fact]
    public async Task Final_response_before_any_provisional_means_no_CANCEL_is_sent()
    {
        await using var h = new SessionHarness();
        SessionNode alice = h.Alice();
        ScriptedPeer peer = h.Peer();
        SipInviteSession caller = h.Call(alice, peer.Uri(), new TestDescriptions("alice"));
        Task<SipInviteOutcome> invite = caller.InviteAsync().AsTask();
        await h.RunUntilAsync(() => peer.Requests("INVITE").Count > 0);
        await h.RunAsync(caller.CancelAsync().AsTask());
        ScriptedPeer.Received request = peer.Requests("INVITE")[0];
        peer.Send(request, peer.Respond(request, 486));
        SipInviteOutcome outcome = await h.RunAsync(invite);
        await h.RunAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(SipInviteOutcomeKind.Cancelled, outcome.Kind);
        Assert.Empty(peer.Requests("CANCEL"));
        Assert.Single(peer.Requests("ACK"));
    }

    [Fact]
    public async Task CANCEL_after_ringing_ends_with_487_between_two_user_agents()
    {
        await using var h = new SessionHarness();
        SessionNode alice = h.Alice();
        SessionNode bob = h.Bob();
        var bobSdp = new TestDescriptions("bob");
        SipInviteSession caller = h.Call(alice, bob.Uri("bob"), new TestDescriptions("alice"));
        Task<SipInviteOutcome> invite = caller.InviteAsync().AsTask();
        await h.RunUntilAsync(() => bob.PendingInvites > 0);
        SipInviteSession callee = h.Answer(bob.TakeInvite(), bobSdp);
        var calleeEvents = new EventRecorder(callee);
        await h.RunAsync(callee.SendProvisionalAsync(180).AsTask());
        await h.RunUntilAsync(() => caller.State == SipInviteSessionState.Early);

        await h.RunAsync(caller.CancelAsync().AsTask());
        SipInviteOutcome outcome = await h.RunAsync(invite);
        await h.RunUntilAsync(() => callee.State == SipInviteSessionState.Terminated);

        Assert.Equal(SipInviteOutcomeKind.Cancelled, outcome.Kind);
        Assert.Equal(487, outcome.StatusCode);
        Assert.Equal(SipSessionEndCause.RemoteCancel, callee.Termination!.Cause);
        Assert.Equal(487, callee.Termination.StatusCode);
        await Assert.ThrowsAsync<SipSessionException>(() => callee.AcceptAsync().AsTask());
        await h.RunAsync(calleeEvents.Completion);
        Assert.Equal(SipSessionEndCause.RemoteCancel, calleeEvents.Terminated!.Cause);
        Assert.Empty(caller.EarlyDialogs);
        h.AssertNoFaults();
    }

    [Fact]
    public async Task A_2xx_crossing_the_CANCEL_is_acknowledged_and_ended_with_BYE()
    {
        await using var h = new SessionHarness();
        SessionNode alice = h.Alice();
        ScriptedPeer peer = h.Peer();
        SipInviteSession caller = h.Call(alice, peer.Uri(), new TestDescriptions("alice"));
        Task<SipInviteOutcome> invite = caller.InviteAsync().AsTask();
        await h.RunUntilAsync(() => peer.Requests("INVITE").Count > 0);
        ScriptedPeer.Received request = peer.Requests("INVITE")[0];
        peer.Send(request, peer.Respond(request, 180));
        await h.RunUntilAsync(() => caller.State == SipInviteSessionState.Early);
        await h.RunAsync(caller.CancelAsync().AsTask());
        await h.RunUntilAsync(() => peer.Requests("CANCEL").Count > 0);

        // The peer answered 200 to the INVITE before it saw the CANCEL; 200 to the CANCEL; no 487.
        peer.Send(request, peer.Respond(request, 200, body: TestDescriptions.Sdp("peer", 1)));
        peer.Send(peer.Requests("CANCEL")[0], peer.Respond(peer.Requests("CANCEL")[0], 200, toTag: null));
        SipInviteOutcome outcome = await h.RunAsync(invite);
        await h.RunUntilAsync(() => peer.Requests("BYE").Count > 0);

        Assert.Equal(SipInviteOutcomeKind.Cancelled, outcome.Kind);
        Assert.Single(peer.Requests("ACK"));
        SipRequest bye = peer.Requests("BYE")[0].Request;
        Assert.Equal("SIP;cause=487;text=\"Request Terminated\"", bye.Headers.Get(SipHeaderNames.Reason));
        Assert.True(peer.Requests("ACK")[0].At <= peer.Requests("BYE")[0].At);
        Assert.Equal(SipSessionEndCause.LocalCancel, caller.Termination!.Cause);
    }

    [Fact]
    public async Task A_487_that_never_arrives_ends_the_attempt_after_64_T1()
    {
        await using var h = new SessionHarness();
        SessionNode alice = h.Alice();
        ScriptedPeer peer = h.Peer();
        SipInviteSession caller = h.Call(alice, peer.Uri(), new TestDescriptions("alice"));
        Task<SipInviteOutcome> invite = caller.InviteAsync().AsTask();
        await h.RunUntilAsync(() => peer.Requests("INVITE").Count > 0);
        ScriptedPeer.Received request = peer.Requests("INVITE")[0];
        peer.Send(request, peer.Respond(request, 183));
        await h.RunUntilAsync(() => caller.State == SipInviteSessionState.Early);
        TimeSpan cancelledAt = h.Clock.Elapsed;
        await h.RunAsync(caller.CancelAsync().AsTask());
        await h.RunUntilAsync(() => peer.Requests("CANCEL").Count > 0);
        peer.Send(peer.Requests("CANCEL")[0], peer.Respond(peer.Requests("CANCEL")[0], 200, toTag: null));

        SipInviteOutcome outcome = await h.RunAsync(invite, TimeSpan.FromSeconds(40));
        Assert.Equal(SipInviteOutcomeKind.Cancelled, outcome.Kind);
        Assert.InRange(h.Clock.Elapsed - cancelledAt, TimeSpan.FromSeconds(31), TimeSpan.FromSeconds(33));
        Assert.Equal(SipSessionEndCause.LocalCancel, caller.Termination!.Cause);
    }

    [Fact]
    public async Task Cancelling_the_InviteAsync_token_sends_CANCEL()
    {
        await using var h = new SessionHarness();
        SessionNode alice = h.Alice();
        SessionNode bob = h.Bob();
        using var cts = new CancellationTokenSource();
        SipInviteSession caller = h.Call(alice, bob.Uri("bob"), new TestDescriptions("alice"));
        Task<SipInviteOutcome> invite = caller.InviteAsync(cts.Token).AsTask();
        await h.RunUntilAsync(() => bob.PendingInvites > 0);
        SipInviteSession callee = h.Answer(bob.TakeInvite(), new TestDescriptions("bob"));
        await h.RunAsync(callee.SendProvisionalAsync(180).AsTask());
        await h.RunUntilAsync(() => caller.State == SipInviteSessionState.Early);
        cts.Cancel();
        SipInviteOutcome outcome = await h.RunAsync(invite);
        Assert.Equal(SipInviteOutcomeKind.Cancelled, outcome.Kind);
        await h.RunUntilAsync(() => callee.State == SipInviteSessionState.Terminated);
    }

    [Fact]
    public async Task Peer_CANCEL_after_our_2xx_has_no_effect()
    {
        await using var h = new SessionHarness();
        ScriptedPeer peer = h.Peer();
        SessionNode bob = h.Bob();
        const string callId = "late-cancel@192.0.2.9";
        string invite = SipInviteSessionCallTests.RawInvite(peer, callId, TestDescriptions.Sdp("peer", 1));
        peer.Send(SessionHarness.BobEndPoint, invite);
        await h.RunUntilAsync(() => bob.PendingInvites > 0);
        SipInviteSession callee = h.Answer(bob.TakeInvite(), new TestDescriptions("bob"));
        Task accept = callee.AcceptAsync().AsTask();
        await h.RunUntilAsync(() => peer.Responses(200).Count > 0);

        // CANCEL with the INVITE's branch and CSeq number (RFC 3261 section 9.1).
        SipRequest original = SipMessageParser.Parse(System.Text.Encoding.UTF8.GetBytes(invite), SipParseMode.Datagram).Message as SipRequest ?? throw new InvalidOperationException();
        SipRequest cancel = SipRequest.Create(SipMethod.Cancel, original.RequestUri, original.From, original.To, callId, new SipCSeq(original.CSeq.Number, SipMethod.Cancel));
        cancel.Headers.Insert(0, SipHeaderNames.Via, original.Headers.Get(SipHeaderNames.Via)!);
        cancel.Headers.Set(SipHeaderNames.MaxForwards, "70");
        peer.Send(SessionHarness.BobEndPoint, cancel.ToString());
        await h.RunUntilAsync(() => peer.All.Any(r => r.Message is SipResponse resp && resp.CSeq.Method == SipMethod.Cancel));
        peer.Send(SessionHarness.BobEndPoint, SipInviteSessionCallTests.RawAck(peer, callId, peer.Responses(200)[0].Response));
        await h.RunAsync(accept);

        Assert.Equal(SipInviteSessionState.Confirmed, callee.State);
        Assert.Empty(peer.Responses(487));
    }
}
