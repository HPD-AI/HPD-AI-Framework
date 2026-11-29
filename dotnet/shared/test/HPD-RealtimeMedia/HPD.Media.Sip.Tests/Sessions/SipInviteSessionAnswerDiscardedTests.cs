#nullable enable

namespace HPD.Media.Sip.Tests.Sessions.Invite;

/// <summary>
/// <see cref="ISipSessionDescriptionHandler.AnswerDiscarded"/>: an answer the handler produced that never reaches the peer
/// is released exactly once (the INVITE or re-INVITE cancelled after the handler returned, a BYE in the early dialog, the
/// session ended or disposed first, a preview answer that no 2xx followed); an answer a 2xx or a reliable provisional
/// carried is delivered and never discarded, even when the call ends later.
/// </summary>
public sealed class SipInviteSessionAnswerDiscardedTests
{
    [Fact]
    public async Task INVITE_cancelled_after_the_handler_returned_discards_its_answer_once()
    {
        await using var h = new SessionHarness();
        (ScriptedPeer peer, SessionNode bob, string invite) = await OfferAsync(h, "discard-cancel@192.0.2.9");
        var bobSdp = new TestDescriptions("bob") { GateIgnoresCancellation = true };
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bobSdp.AnswerGate = () => release.Task;
        SipInviteSession callee = h.Answer(bob.TakeInvite(), bobSdp);
        Task accept = callee.AcceptAsync().AsTask();
        await h.RunAsync(TimeSpan.FromMilliseconds(200));

        peer.Send(SessionHarness.BobEndPoint, Cancel(invite));
        await h.RunUntilAsync(() => peer.Responses(487).Count > 0);
        release.TrySetResult();
        await Assert.ThrowsAsync<SipSessionException>(() => h.RunAsync(accept));
        await h.RunAsync(TimeSpan.FromSeconds(2));

        Assert.Single(bobSdp.Answered);
        SipOfferContext discarded = Assert.Single(bobSdp.Discarded);
        Assert.Same(bobSdp.Answered[0].Context, discarded);
        Assert.Equal(SipOfferKind.InitialInvite, discarded.Kind);
        Assert.DoesNotContain(peer.Responses(200), r => r.Response.CSeq.Method == SipMethod.Invite);
        h.AssertNoFaults();
    }

    [Fact]
    public async Task INVITE_cancelled_while_the_handler_works_produces_no_answer_to_discard()
    {
        await using var h = new SessionHarness();
        (ScriptedPeer peer, SessionNode bob, string invite) = await OfferAsync(h, "discard-cancel-early@192.0.2.9");
        var bobSdp = new TestDescriptions("bob");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bobSdp.AnswerGate = () => release.Task;
        SipInviteSession callee = h.Answer(bob.TakeInvite(), bobSdp);
        Task accept = callee.AcceptAsync().AsTask();
        await h.RunAsync(TimeSpan.FromMilliseconds(200));

        peer.Send(SessionHarness.BobEndPoint, Cancel(invite));
        await Assert.ThrowsAsync<SipSessionException>(() => h.RunAsync(accept));
        await h.RunAsync(TimeSpan.FromSeconds(1));

        Assert.Empty(bobSdp.Answered);
        Assert.Empty(bobSdp.Discarded);
    }

    [Fact]
    public async Task Early_BYE_before_the_2xx_discards_the_answer_once()
    {
        await using var h = new SessionHarness();
        (ScriptedPeer peer, SessionNode bob, _) = await OfferAsync(h, "discard-bye@192.0.2.9");
        var bobSdp = new TestDescriptions("bob") { GateIgnoresCancellation = true };
        SipInviteSession callee = h.Answer(bob.TakeInvite(), bobSdp);
        await h.RunAsync(callee.SendProvisionalAsync(180).AsTask());
        await h.RunUntilAsync(() => peer.Responses(180).Count > 0);
        string tag = peer.Responses(180)[0].Response.To.Tag!;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bobSdp.AnswerGate = () => release.Task;
        Task accept = callee.AcceptAsync().AsTask();
        await h.RunAsync(TimeSpan.FromMilliseconds(200));

        peer.Send(SessionHarness.BobEndPoint, SipInviteSessionCallTests.RawInDialog(peer, "BYE", 2, "discard-bye@192.0.2.9", tag));
        await h.RunAsync(TimeSpan.FromMilliseconds(200));
        release.TrySetResult();
        await Assert.ThrowsAsync<SipSessionException>(() => h.RunAsync(accept));
        await h.RunAsync(TimeSpan.FromSeconds(1));

        Assert.Equal(SipSessionEndCause.RemoteBye, callee.Termination!.Cause);
        Assert.Equal(SipOfferKind.InitialInvite, Assert.Single(bobSdp.Discarded).Kind);
        h.AssertNoFaults();
    }

    [Fact]
    public async Task Session_stopped_before_the_answer_goes_out_discards_it_once()
    {
        await using var h = new SessionHarness();
        (ScriptedPeer peer, SessionNode bob, _) = await OfferAsync(h, "discard-dispose@192.0.2.9");
        var bobSdp = new TestDescriptions("bob") { GateIgnoresCancellation = true };
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bobSdp.AnswerGate = () => release.Task;
        SipInviteSession callee = h.Answer(bob.TakeInvite(), bobSdp);
        Task accept = callee.AcceptAsync().AsTask();
        await h.RunAsync(TimeSpan.FromMilliseconds(200));

        // The user agent shuts down while the handler works (its executor stops); the handler then returns its answer.
        Task stopping = bob.Dialogs.DisposeAsync().AsTask();
        release.TrySetResult();
        await stopping.WaitAsync(TimeSpan.FromSeconds(10));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => accept.WaitAsync(TimeSpan.FromSeconds(10)));
        await h.RunAsync(TimeSpan.FromSeconds(1));

        Assert.Equal(SipInviteSessionState.Terminated, callee.State);
        Assert.Equal(SipOfferKind.InitialInvite, Assert.Single(bobSdp.Discarded).Kind);
        Assert.DoesNotContain(peer.Responses(200), r => r.Response.CSeq.Method == SipMethod.Invite);
    }

    [Fact]
    public async Task Preview_answer_that_no_2xx_followed_is_discarded_once_when_the_INVITE_is_cancelled()
    {
        await using var h = new SessionHarness();
        (ScriptedPeer peer, SessionNode bob, string invite) = await OfferAsync(h, "discard-preview@192.0.2.9");
        var bobSdp = new TestDescriptions("bob");
        SipInviteSession callee = h.Answer(bob.TakeInvite(), bobSdp);
        await h.RunAsync(callee.SendProvisionalAsync(183, includeBody: true).AsTask());
        await h.RunUntilAsync(() => peer.Responses(183).Count > 0);
        Assert.False(peer.Responses(183)[0].Response.Body.IsEmpty);

        peer.Send(SessionHarness.BobEndPoint, Cancel(invite));
        await h.RunUntilAsync(() => callee.State == SipInviteSessionState.Terminated);
        await h.RunAsync(TimeSpan.FromSeconds(1));

        Assert.Equal(SipSessionEndCause.RemoteCancel, callee.Termination!.Cause);
        Assert.Same(Assert.Single(bobSdp.Answered).Context, Assert.Single(bobSdp.Discarded));
    }

    [Fact]
    public async Task Preview_answer_repeated_in_the_2xx_is_delivered_and_never_discarded()
    {
        await using var h = new SessionHarness();
        (ScriptedPeer peer, SessionNode bob, _) = await OfferAsync(h, "discard-preview-2xx@192.0.2.9");
        var bobSdp = new TestDescriptions("bob");
        SipInviteSession callee = h.Answer(bob.TakeInvite(), bobSdp);
        await h.RunAsync(callee.SendProvisionalAsync(183, includeBody: true).AsTask());
        Task accept = callee.AcceptAsync().AsTask();
        await h.RunUntilAsync(() => peer.Responses(200).Count > 0);
        SipResponse ok = peer.Responses(200)[0].Response;
        peer.Send(SessionHarness.BobEndPoint, SipInviteSessionCallTests.RawAck(peer, "discard-preview-2xx@192.0.2.9", ok));
        await h.RunAsync(accept);

        // The call ends later: the delivered answer is the session end's business, not AnswerDiscarded's.
        peer.Send(SessionHarness.BobEndPoint, SipInviteSessionCallTests.RawInDialog(peer, "BYE", 2, "discard-preview-2xx@192.0.2.9", ok.To.Tag!));
        await h.RunUntilAsync(() => callee.State == SipInviteSessionState.Terminated);

        Assert.Single(bobSdp.Answered);
        Assert.Empty(bobSdp.Discarded);
    }

    [Fact]
    public async Task Answer_in_a_reliable_provisional_is_delivered_and_never_discarded_when_the_INVITE_is_cancelled()
    {
        await using var h = new SessionHarness();
        ScriptedPeer peer = h.Peer();
        SessionNode bob = h.Bob(new SipReliableProvisionalsExtensionFactory(SipReliableProvisionals.WhenRequired, offerToPeers: true));
        const string callId = "discard-100rel@192.0.2.9";
        string invite = SipInviteSessionCallTests.RawInvite(peer, callId, TestDescriptions.Sdp("peer", 1), extra: "Supported: 100rel");
        peer.Send(SessionHarness.BobEndPoint, invite);
        await h.RunUntilAsync(() => bob.PendingInvites > 0);
        var bobSdp = new TestDescriptions("bob");
        SipInviteSession callee = h.Answer(bob.TakeInvite(), bobSdp);
        await h.RunAsync(callee.SendProvisionalAsync(183, includeBody: true, reliable: true).AsTask());
        await h.RunUntilAsync(() => peer.Responses(183).Count > 0);
        Assert.Equal("100rel", peer.Responses(183)[0].Response.Headers.Get(SipHeaderNames.Require));

        peer.Send(SessionHarness.BobEndPoint, Cancel(invite));
        await h.RunUntilAsync(() => callee.State == SipInviteSessionState.Terminated);
        await h.RunAsync(TimeSpan.FromSeconds(1));

        Assert.Single(bobSdp.Answered);
        Assert.Empty(bobSdp.Discarded);
    }

    [Fact]
    public async Task ReINVITE_cancelled_after_the_handler_returned_discards_its_answer_once()
    {
        await using var h = new SessionHarness();
        var bobSdp = new TestDescriptions("bob") { GateIgnoresCancellation = true };
        (SipInviteSession caller, SipInviteSession callee, _, _) = await SipInviteSessionCallTests.EstablishAsync(h, bobSdp: bobSdp);
        int answeredBefore = bobSdp.Answered.Count;
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bobSdp.AnswerGate = () => release.Task;
        Task<SipModifyOutcome> modify = caller.ModifyAsync().AsTask();
        await h.RunUntilAsync(() => h.Sent(SessionHarness.BobEndPoint, "SIP/2.0 100").Count > 0);
        await h.RunAsync(caller.CancelModifyAsync().AsTask());
        await h.RunUntilAsync(() => modify.IsCompleted);
        release.TrySetResult();
        await h.RunAsync(TimeSpan.FromSeconds(2));

        Assert.Equal(SipModifyOutcomeKind.Rejected, (await modify).Kind);
        Assert.Equal(answeredBefore + 1, bobSdp.Answered.Count);
        SipOfferContext discarded = Assert.Single(bobSdp.Discarded);
        Assert.Equal(SipOfferKind.Reinvite, discarded.Kind);
        Assert.Same(bobSdp.Answered[^1].Context, discarded);
        Assert.Equal(SipInviteSessionState.Confirmed, callee.State);

        // The session goes on from the old descriptions; the next exchange works and discards nothing more.
        Assert.Equal(SipModifyOutcomeKind.Accepted, (await h.RunAsync(caller.ModifyAsync().AsTask())).Kind);
        Assert.Single(bobSdp.Discarded);
        h.AssertNoFaults();
    }

    [Fact]
    public async Task UPDATE_answer_whose_2xx_cannot_go_out_is_discarded_once()
    {
        await using var h = new SessionHarness();
        SessionNode alice = h.Alice();
        SessionNode bob = h.Bob();
        var bobSdp = new TestDescriptions("bob") { GateIgnoresCancellation = true };
        SipInviteSession caller = h.Call(alice, bob.Uri("bob"), new TestDescriptions("alice"));
        Task<SipInviteOutcome> invite = caller.InviteAsync().AsTask();
        await h.RunUntilAsync(() => bob.PendingInvites > 0);
        SipInviteSession callee = h.Answer(bob.TakeInvite(), bobSdp);
        Task accept = callee.AcceptAsync().AsTask();
        Assert.Equal(SipInviteOutcomeKind.Connected, (await h.RunAsync(invite)).Kind);
        await h.RunAsync(accept);

        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bobSdp.AnswerGate = () => release.Task;
        Task<SipModifyOutcome> modify = caller.ModifyAsync(new SipModifyOptions { Method = SipModifyMethod.Update }).AsTask();
        await h.RunUntilAsync(() => h.Sent(SessionHarness.AliceEndPoint, "UPDATE ").Count > 0);
        await h.RunAsync(TimeSpan.FromMilliseconds(200));

        // The callee's user agent shuts down while its handler works on the UPDATE's answer (its executor stops); the
        // handler then returns the answer, which can no longer go out.
        Task stopping = bob.Dialogs.DisposeAsync().AsTask();
        release.TrySetResult();
        await stopping.WaitAsync(TimeSpan.FromSeconds(10));
        await h.RunAsync(TimeSpan.FromSeconds(2));

        SipOfferContext discarded = Assert.Single(bobSdp.Discarded);
        Assert.Equal(SipOfferKind.Update, discarded.Kind);
        Assert.DoesNotContain(h.Sent(SessionHarness.BobEndPoint, "SIP/2.0 200"), p => SessionHarness.Parse(p).CSeq.Method == SipMethod.Update);
        await h.RunUntilAsync(() => modify.IsCompleted);
        Assert.NotEqual(SipModifyOutcomeKind.Accepted, (await modify).Kind);
    }

    [Fact]
    public async Task Delivered_answers_are_never_discarded_when_the_call_ends()
    {
        await using var h = new SessionHarness();
        var bobSdp = new TestDescriptions("bob");
        (SipInviteSession caller, SipInviteSession callee, _, _) = await SipInviteSessionCallTests.EstablishAsync(h, bobSdp: bobSdp);
        Assert.Equal(SipModifyOutcomeKind.Accepted, (await h.RunAsync(caller.ModifyAsync().AsTask())).Kind);
        Assert.Equal(SipModifyOutcomeKind.Accepted, (await h.RunAsync(caller.ModifyAsync(new SipModifyOptions { Method = SipModifyMethod.Update }).AsTask())).Kind);
        await h.RunAsync(caller.EndAsync().AsTask());
        await h.RunUntilAsync(() => callee.State == SipInviteSessionState.Terminated);
        await h.RunAsync(callee.DisposeAsync().AsTask());

        Assert.Equal(3, bobSdp.Answered.Count);
        Assert.Empty(bobSdp.Discarded);
    }

    /// <summary>Sends an INVITE with an offer from a scripted peer to Bob and waits for it to arrive.</summary>
    private static async Task<(ScriptedPeer Peer, SessionNode Bob, string Invite)> OfferAsync(SessionHarness h, string callId)
    {
        ScriptedPeer peer = h.Peer();
        SessionNode bob = h.Bob();
        string invite = SipInviteSessionCallTests.RawInvite(peer, callId, TestDescriptions.Sdp("peer", 1));
        peer.Send(SessionHarness.BobEndPoint, invite);
        await h.RunUntilAsync(() => bob.PendingInvites > 0);
        return (peer, bob, invite);
    }

    /// <summary>The CANCEL of a raw INVITE (RFC 3261 section 9.1).</summary>
    private static string Cancel(string inviteText)
    {
        var invite = (SipRequest)SipMessageParser.Parse(System.Text.Encoding.UTF8.GetBytes(inviteText), SipParseMode.Datagram).Message!;
        var cancel = SipRequest.Create(SipMethod.Cancel, invite.RequestUri, invite.From, invite.To, invite.CallId, new SipCSeq(invite.CSeq.Number, SipMethod.Cancel));
        cancel.Headers.Insert(0, SipHeaderNames.Via, invite.Headers.Get(SipHeaderNames.Via)!);
        cancel.Headers.Set(SipHeaderNames.MaxForwards, "70");
        return cancel.ToString();
    }
}
