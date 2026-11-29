#nullable enable

namespace HPD.Media.Sip.Tests.Sessions.Invite;

/// <summary>
/// Glare and overlapping requests (RFC 3261 sections 14.1 and 14.2, RFC 5407, RFC 3311 section 5.2; decision 23; design
/// 8.7 and 13.3), with fake time: crossed re-INVITEs and their RFC 3261 retry delays, overlapping incoming INVITEs (500
/// with Retry-After 0-10), re-INVITE before the ACK (491), UPDATE while our offer is pending (491), CANCEL of a
/// re-INVITE (rollback once), 500 with Retry-After, and 481/408 ending the session.
/// </summary>
public sealed class SipInviteSessionGlareTests
{
    [Fact]
    public async Task Crossed_reINVITEs_both_get_491_and_retry_with_RFC_3261_delays()
    {
        // 50 ms one-way latency: both re-INVITEs are on the wire before either arrives.
        await using var h = new SessionHarness(seed: 11, latency: TimeSpan.FromMilliseconds(50));
        (SipInviteSession caller, SipInviteSession callee, TestDescriptions aliceSdp, TestDescriptions bobSdp) = await SipInviteSessionCallTests.EstablishAsync(h);
        TimeSpan start = h.Clock.Elapsed;
        Task<SipModifyOutcome> fromCaller = caller.ModifyAsync().AsTask();
        Task<SipModifyOutcome> fromCallee = callee.ModifyAsync().AsTask();
        await h.RunUntilAsync(() => fromCaller.IsCompleted && fromCallee.IsCompleted, TimeSpan.FromSeconds(20));

        Assert.Equal(SipModifyOutcomeKind.Accepted, (await fromCaller).Kind);
        Assert.Equal(SipModifyOutcomeKind.Accepted, (await fromCallee).Kind);
        Assert.Single(h.Sent(SessionHarness.AliceEndPoint, "SIP/2.0 491"));
        Assert.Single(h.Sent(SessionHarness.BobEndPoint, "SIP/2.0 491"));

        // Each side rolled back exactly once.
        Assert.Single(aliceSdp.Failed);
        Assert.Single(bobSdp.Failed);
        Assert.Equal(491, aliceSdp.Failed[0].Response!.StatusCode);

        // The callee (not the Call-ID owner) retries after 0-2 s, the caller (owner) after 2.1-4 s, in 10 ms steps.
        IReadOnlyList<TimeSpan> callerInvites = h.Sent(SessionHarness.AliceEndPoint, "INVITE ").Skip(1).Select(p => p.SentAt - start).ToList();
        IReadOnlyList<TimeSpan> calleeInvites = h.Sent(SessionHarness.BobEndPoint, "INVITE ").Select(p => p.SentAt - start).ToList();
        Assert.Equal(2, callerInvites.Count);
        Assert.Equal(2, calleeInvites.Count);
        TimeSpan callee491 = h.Sent(SessionHarness.AliceEndPoint, "SIP/2.0 491")[0].SentAt - start + TimeSpan.FromMilliseconds(50);
        TimeSpan caller491 = h.Sent(SessionHarness.BobEndPoint, "SIP/2.0 491")[0].SentAt - start + TimeSpan.FromMilliseconds(50);
        Assert.InRange(calleeInvites[1] - callee491, TimeSpan.Zero, TimeSpan.FromSeconds(2.0001));
        Assert.InRange(callerInvites[1] - caller491, TimeSpan.FromSeconds(2.1), TimeSpan.FromSeconds(4.0001));
        Assert.Contains(h.Draws, d => d.Min == 210 && d.Max == 401);
        Assert.Contains(h.Draws, d => d.Min == 0 && d.Max == 201);

        // Exactly one retry wins at a time: no second 491.
        Assert.True(calleeInvites[1] < callerInvites[1]);
        h.AssertNoFaults();
    }

    [Fact]
    public async Task Glare_retries_give_up_after_three_491s()
    {
        await using var h = new SessionHarness();
        (SipInviteSession caller, _, TestDescriptions aliceSdp, _) = await EstablishWithPeerAsync(h, out ScriptedPeer peer, out Func<SipResponse> lastOk);
        peer.AutoReply = r => r.Message is SipRequest { Method.Name: "INVITE" } ? peer.Respond(r, 491, toTag: null) : null;
        SipModifyOutcome outcome = await h.RunAsync(caller.ModifyAsync().AsTask(), TimeSpan.FromSeconds(30));
        Assert.Equal(SipModifyOutcomeKind.Rejected, outcome.Kind);
        Assert.Equal(491, outcome.StatusCode);
        Assert.Equal(4, peer.Requests("INVITE").Count - 1);
        Assert.Equal(4, aliceSdp.Failed.Count);
    }

    [Fact]
    public async Task Server_error_with_short_Retry_After_is_retried_after_that_delay()
    {
        await using var h = new SessionHarness();
        (SipInviteSession caller, _, _, _) = await EstablishWithPeerAsync(h, out ScriptedPeer peer, out _);
        int count = 0;
        peer.AutoReply = r =>
        {
            if (r.Message is not SipRequest { Method.Name: "INVITE" })
            {
                return null;
            }

            return ++count == 1 ? peer.Respond(r, 500, toTag: null, extraHeaders: "Retry-After: 3") : peer.Respond(r, 200, toTag: null, body: TestDescriptions.Sdp("peer", 5));
        };
        SipModifyOutcome outcome = await h.RunAsync(caller.ModifyAsync().AsTask(), TimeSpan.FromSeconds(20));
        Assert.Equal(SipModifyOutcomeKind.Accepted, outcome.Kind);
        IReadOnlyList<ScriptedPeer.Received> invites = peer.Requests("INVITE");
        Assert.InRange(invites[^1].At - invites[^2].At, TimeSpan.FromSeconds(2.99), TimeSpan.FromSeconds(3.1));
    }

    [Fact]
    public async Task Second_INVITE_before_our_final_to_the_first_gets_500_with_Retry_After_0_to_10()
    {
        await using var h = new SessionHarness();
        ScriptedPeer peer = h.Peer();
        SessionNode bob = h.Bob();
        const string callId = "overlap@192.0.2.9";
        peer.Send(SessionHarness.BobEndPoint, SipInviteSessionCallTests.RawInvite(peer, callId, TestDescriptions.Sdp("peer", 1)));
        await h.RunUntilAsync(() => bob.PendingInvites > 0);
        SipInviteSession callee = h.Answer(bob.TakeInvite(), new TestDescriptions("bob"));
        await h.RunAsync(callee.SendProvisionalAsync(180).AsTask());
        await h.RunUntilAsync(() => peer.Responses(180).Count > 0);
        string tag = peer.Responses(180)[0].Response.To.Tag!;

        peer.Send(SessionHarness.BobEndPoint, SipInviteSessionCallTests.RawInDialog(peer, "INVITE", 2, callId, tag, TestDescriptions.Sdp("peer", 2)));
        await h.RunUntilAsync(() => peer.Responses(500).Count > 0);
        SipResponse error = peer.Responses(500)[0].Response;
        Assert.True(error.Headers.TryGet(SipHeaderFields.RetryAfter, out SipRetryAfter? retryAfter));
        Assert.InRange(retryAfter.Seconds, 0u, 10u);
        Assert.Contains(h.Draws, d => d.Min == 0 && d.Max == 11);
        Assert.Equal(SipInviteSessionState.Early, callee.State);
    }

    [Fact]
    public async Task ReINVITE_before_the_ACK_gets_491()
    {
        await using var h = new SessionHarness();
        ScriptedPeer peer = h.Peer();
        SessionNode bob = h.Bob();
        const string callId = "early-reinvite@192.0.2.9";
        peer.Send(SessionHarness.BobEndPoint, SipInviteSessionCallTests.RawInvite(peer, callId, TestDescriptions.Sdp("peer", 1)));
        await h.RunUntilAsync(() => bob.PendingInvites > 0);
        SipInviteSession callee = h.Answer(bob.TakeInvite(), new TestDescriptions("bob"));
        Task accept = callee.AcceptAsync().AsTask();
        await h.RunUntilAsync(() => peer.Responses(200).Count > 0);
        SipResponse ok = peer.Responses(200)[0].Response;

        // RFC 5407 section 3.1.5: the re-INVITE overtook the ACK.
        peer.Send(SessionHarness.BobEndPoint, SipInviteSessionCallTests.RawInDialog(peer, "INVITE", 2, callId, ok.To.Tag!, TestDescriptions.Sdp("peer", 2)));
        await h.RunUntilAsync(() => peer.Responses(491).Count > 0);
        peer.Send(SessionHarness.BobEndPoint, SipInviteSessionCallTests.RawAck(peer, callId, ok));
        await h.RunAsync(accept);
        Assert.Equal(SipInviteSessionState.Confirmed, callee.State);
    }

    [Fact]
    public async Task UPDATE_while_our_offer_is_pending_gets_491()
    {
        await using var h = new SessionHarness();
        (SipInviteSession caller, _, TestDescriptions aliceSdp, _) = await EstablishWithPeerAsync(h, out ScriptedPeer peer, out Func<SipResponse> lastOk);
        Task<SipModifyOutcome> update = caller.ModifyAsync(new SipModifyOptions { Method = SipModifyMethod.Update }).AsTask();
        await h.RunUntilAsync(() => peer.Requests("UPDATE").Count > 0);
        SipRequest ours = peer.Requests("UPDATE")[0].Request;

        // The peer's own UPDATE with an offer crosses ours.
        peer.Send(SessionHarness.AliceEndPoint, PeerRequest(peer, "UPDATE", 50, ours, TestDescriptions.Sdp("peer", 7)));
        await h.RunUntilAsync(() => peer.Responses(491).Count > 0);
        peer.Send(peer.Requests("UPDATE")[0], peer.Respond(peer.Requests("UPDATE")[0], 491, toTag: null));
        await h.RunUntilAsync(() => update.IsCompleted || peer.Requests("UPDATE").Count > 1, TimeSpan.FromSeconds(5));
        Assert.Equal("offer-failed Update 491", aliceSdp.Log.First(l => l.StartsWith("offer-failed", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task CANCEL_of_a_reINVITE_rolls_the_offer_back_once()
    {
        await using var h = new SessionHarness();
        var bobSdp = new TestDescriptions("bob");
        (SipInviteSession caller, SipInviteSession callee, TestDescriptions aliceSdp, _) = await SipInviteSessionCallTests.EstablishAsync(h, bobSdp: bobSdp);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int answeredBefore = bobSdp.Answered.Count;
        bobSdp.AnswerGate = () => release.Task;
        Task<SipModifyOutcome> modify = caller.ModifyAsync().AsTask();
        await h.RunUntilAsync(() => h.Sent(SessionHarness.BobEndPoint, "SIP/2.0 100").Count > 0);
        await h.RunAsync(caller.CancelModifyAsync().AsTask());
        await h.RunUntilAsync(() => modify.IsCompleted);
        release.SetResult();
        await h.RunAsync(TimeSpan.FromSeconds(2));

        SipModifyOutcome outcome = await modify;
        Assert.Equal(SipModifyOutcomeKind.Rejected, outcome.Kind);
        Assert.Equal(487, outcome.StatusCode);
        Assert.Single(aliceSdp.Failed);
        Assert.Equal(SipOfferKind.Reinvite, aliceSdp.Failed[0].Context.Kind);
        Assert.Equal(SipInviteSessionState.Confirmed, caller.State);
        Assert.Equal(SipInviteSessionState.Confirmed, callee.State);
        Assert.Single(h.Sent(SessionHarness.AliceEndPoint, "CANCEL "));

        // The callee's handler was still working on the offer when the CANCEL arrived: its token fired, no answer went
        // out, and its next exchange starts from the old descriptions (no 2xx followed the 487).
        Assert.Equal(answeredBefore, bobSdp.Answered.Count);
        Assert.DoesNotContain("answer Reinvite", bobSdp.Log);
        SipModifyOutcome next = await h.RunAsync(callee.ModifyAsync().AsTask());
        Assert.Equal(SipModifyOutcomeKind.Accepted, next.Kind);
        h.AssertNoFaults();
    }

    [Theory]
    [InlineData(481, SipSessionEndCause.DialogTerminated)]
    [InlineData(408, SipSessionEndCause.Timeout)]
    public async Task ReINVITE_answered_481_or_408_ends_the_session(int status, SipSessionEndCause cause)
    {
        await using var h = new SessionHarness();
        (SipInviteSession caller, _, TestDescriptions aliceSdp, _) = await EstablishWithPeerAsync(h, out ScriptedPeer peer, out _);
        peer.AutoReply = r => r.Message switch
        {
            SipRequest { Method.Name: "INVITE" } => peer.Respond(r, status, toTag: null),
            SipRequest { Method.Name: "BYE" } => peer.Respond(r, 200, toTag: null),
            _ => null
        };
        SipModifyOutcome outcome = await h.RunAsync(caller.ModifyAsync().AsTask());
        await h.RunUntilAsync(() => caller.State == SipInviteSessionState.Terminated);
        Assert.Equal(SipModifyOutcomeKind.Terminated, outcome.Kind);
        Assert.Equal(cause, caller.Termination!.Cause);
        Assert.Equal("offer-failed Reinvite " + status, aliceSdp.Log[^1]);

        // 481 ended the dialog; 408 ended only the INVITE usage, so a BYE goes out (design 7.4).
        await h.RunAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(status == 408 ? 1 : 0, peer.Requests("BYE").Count);
    }

    /// <summary>Establishes a call from Alice to the scripted peer (which answers with SDP and absorbs the ACK).</summary>
    private static Task<(SipInviteSession Caller, ScriptedPeer? Unused, TestDescriptions AliceSdp, int Zero)> EstablishWithPeerAsync(SessionHarness h, out ScriptedPeer peer, out Func<SipResponse> lastOk)
    {
        ScriptedPeer created = h.Peer();
        peer = created;
        SipResponse? ok = null;
        lastOk = () => ok!;
        return Run();

        async Task<(SipInviteSession, ScriptedPeer?, TestDescriptions, int)> Run()
        {
            SessionNode alice = h.Alice();
            var aliceSdp = new TestDescriptions("alice");
            SipInviteSession caller = h.Call(alice, created.Uri(), aliceSdp);
            Task<SipInviteOutcome> invite = caller.InviteAsync().AsTask();
            await h.RunUntilAsync(() => created.Requests("INVITE").Count > 0);
            ScriptedPeer.Received request = created.Requests("INVITE")[0];
            string text = created.Respond(request, 200, "peer", TestDescriptions.Sdp("peer", 1));
            created.Send(request, text);
            SipInviteOutcome outcome = await h.RunAsync(invite);
            Assert.Equal(SipInviteOutcomeKind.Connected, outcome.Kind);
            ok = outcome.Response;
            return (caller, null, aliceSdp, 0);
        }
    }

    /// <summary>A request from the scripted peer in the dialog of a request Alice sent it (tags swapped).</summary>
    private static string PeerRequest(ScriptedPeer peer, string method, uint cseq, SipRequest fromAlice, string? sdp)
    {
        var request = SipRequest.Create(SipMethod.Parse(method), fromAlice.Contact.Count > 0 ? fromAlice.Contact[0].Address!.Uri : SipUri.Parse("sip:alice@192.0.2.1"), fromAlice.To, fromAlice.From, fromAlice.CallId, new SipCSeq(cseq, SipMethod.Parse(method)));
        request.Headers.Insert(0, SipHeaderNames.Via, "SIP/2.0/UDP 192.0.2.9:5060;branch=z9hG4bKpeer" + method + cseq);
        request.Headers.Set(SipHeaderNames.MaxForwards, "70");
        request.Headers.Add(SipHeaderNames.Contact, "<" + peer.Uri() + ">");
        if (sdp is not null)
        {
            request.SetBody(SipBody.Sdp(sdp));
        }

        return request.ToString();
    }
}
