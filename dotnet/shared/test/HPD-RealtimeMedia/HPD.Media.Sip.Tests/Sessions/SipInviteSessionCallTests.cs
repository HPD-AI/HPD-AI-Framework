#nullable enable

using HPD.Media.Sip.Tests.Transport;

namespace HPD.Media.Sip.Tests.Sessions.Invite;

/// <summary>
/// End-to-end INVITE sessions between two user agents over the loop transport, with real transaction and dialog layers on
/// both sides and fake time (design 13.3): establishment, BYE in both directions, rejection and retry, 3xx, early media,
/// BYE in an early dialog, 2xx retransmission and the ACK timeout, the held BYE, and loss and duplication.
/// </summary>
public sealed class SipInviteSessionCallTests
{
    [Fact]
    public async Task Call_is_established_and_ended_by_the_caller()
    {
        await using var h = new SessionHarness();
        SessionNode alice = h.Alice();
        SessionNode bob = h.Bob();
        var aliceSdp = new TestDescriptions("alice");
        var bobSdp = new TestDescriptions("bob");
        SipInviteSession caller = h.Call(alice, bob.Uri("bob"), aliceSdp);
        var callerEvents = new EventRecorder(caller);
        Task<SipInviteOutcome> invite = caller.InviteAsync().AsTask();
        await h.RunUntilAsync(() => bob.PendingInvites > 0);

        SipInviteSession callee = h.Answer(bob.TakeInvite(), bobSdp);
        var calleeEvents = new EventRecorder(callee);
        Assert.Equal(SipInviteSessionState.Incoming, callee.State);
        await h.RunAsync(callee.SendProvisionalAsync(180).AsTask());
        await h.RunUntilAsync(() => caller.State == SipInviteSessionState.Early);
        await h.RunAsync(callee.AcceptAsync().AsTask());
        SipInviteOutcome outcome = await h.RunAsync(invite);

        Assert.Equal(SipInviteOutcomeKind.Connected, outcome.Kind);
        Assert.Equal(SipInviteSessionState.Confirmed, caller.State);
        Assert.Equal(SipInviteSessionState.Confirmed, callee.State);
        Assert.Equal(["offer InitialInvite", "apply InitialInvite " + callee.LocalParty.Tag], aliceSdp.Log);
        Assert.Equal(["answer InitialInvite"], bobSdp.Log);
        Assert.Equal(caller.CallId, callee.CallId);

        await h.RunAsync(caller.EndAsync(new SipReason("Q.850", 16, "Normal call clearing")).AsTask());
        await h.RunUntilAsync(() => callee.State == SipInviteSessionState.Terminated);
        Assert.Equal(SipSessionEndCause.LocalBye, caller.Termination!.Cause);
        Assert.Equal(SipSessionEndCause.RemoteBye, callee.Termination!.Cause);
        Assert.Equal(16, callee.Termination.Reason!.Cause);
        await h.RunAsync(Task.WhenAll(callerEvents.Completion, calleeEvents.Completion));
        Assert.IsType<SipSessionEvent.Provisional>(callerEvents.Events[0]);
        Assert.IsType<SipSessionEvent.Connected>(callerEvents.Events[1]);
        Assert.IsType<SipSessionEvent.Terminated>(callerEvents.Events[^1]);
        Assert.IsType<SipSessionEvent.Connected>(calleeEvents.Events[0]);
        Assert.IsType<SipSessionEvent.Terminated>(calleeEvents.Events[^1]);
        Assert.Single(h.Sent(SessionHarness.AliceEndPoint, "ACK "));
        Assert.Single(h.Sent(SessionHarness.AliceEndPoint, "BYE "));
        h.AssertNoFaults();
    }

    [Fact]
    public async Task Callee_ends_the_call_with_BYE()
    {
        await using var h = new SessionHarness();
        (SipInviteSession caller, SipInviteSession callee, _, _) = await EstablishAsync(h);

        await h.RunAsync(callee.EndAsync().AsTask());
        await h.RunUntilAsync(() => caller.State == SipInviteSessionState.Terminated);
        Assert.Equal(SipSessionEndCause.RemoteBye, caller.Termination!.Cause);
        Assert.Equal(SipSessionEndedBy.Remote, caller.Termination.EndedBy);
        Assert.Equal(SipSessionEndCause.LocalBye, callee.Termination!.Cause);
        h.AssertNoFaults();
    }

    [Fact]
    public async Task Rejected_INVITE_can_be_retried_in_the_same_session()
    {
        await using var h = new SessionHarness();
        SessionNode alice = h.Alice();
        SessionNode bob = h.Bob();
        var aliceSdp = new TestDescriptions("alice");
        SipInviteSession caller = h.Call(alice, bob.Uri("bob"), aliceSdp);
        Task<SipInviteOutcome> invite = caller.InviteAsync().AsTask();
        await h.RunUntilAsync(() => bob.PendingInvites > 0);
        SipIncomingInvite first = bob.TakeInvite();
        uint firstCSeq = first.Request.CSeq.Number;
        await h.RunAsync(first.RejectAsync(488, decorate: r => r.Headers.Set(SipHeaderNames.Warning, "305 bob \"Incompatible media format\"")).AsTask());
        SipInviteOutcome rejected = await h.RunAsync(invite);

        Assert.Equal(SipInviteOutcomeKind.Rejected, rejected.Kind);
        Assert.Equal(488, rejected.StatusCode);
        Assert.True(rejected.CanRetry);
        Assert.Equal(SipSessionEndCause.RemoteReject, rejected.Termination!.Cause);
        Assert.Equal(["offer InitialInvite", "offer-failed InitialInvite 488"], aliceSdp.Log);

        // FreeSWITCH's 488 to a best-effort SDES offer: the caller re-offers in the same session (design 8.3, finding 9).
        Task<SipInviteOutcome> retry = caller.RetryAsync(r => r.Headers.Set(SipHeaderNames.Subject, "retry")).AsTask();
        await h.RunUntilAsync(() => bob.PendingInvites > 0);
        SipIncomingInvite second = bob.TakeInvite();
        Assert.Equal(first.Request.CallId, second.Request.CallId);
        Assert.Equal(first.Request.From.Tag, second.Request.From.Tag);
        Assert.Equal(firstCSeq + 1, second.Request.CSeq.Number);
        Assert.NotEqual(first.Request.TopVia!.Branch, second.Request.TopVia!.Branch);
        Assert.Equal("retry", second.Request.Headers.Get(SipHeaderNames.Subject));
        SipInviteSession callee = h.Answer(second, new TestDescriptions("bob"));
        await h.RunAsync(callee.AcceptAsync().AsTask());
        SipInviteOutcome connected = await h.RunAsync(retry);
        Assert.Equal(SipInviteOutcomeKind.Connected, connected.Kind);
        Assert.Null(caller.Termination);
        Assert.Equal(SipInviteSessionState.Confirmed, caller.State);
        h.AssertNoFaults();
    }

    [Fact]
    public async Task Rejected_INVITE_without_retry_ends_after_64_T1()
    {
        await using var h = new SessionHarness();
        SessionNode alice = h.Alice();
        SessionNode bob = h.Bob();
        SipInviteSession caller = h.Call(alice, bob.Uri("bob"), new TestDescriptions("alice"));
        var events = new EventRecorder(caller);
        Task<SipInviteOutcome> invite = caller.InviteAsync().AsTask();
        await h.RunUntilAsync(() => bob.PendingInvites > 0);
        await h.RunAsync(bob.TakeInvite().RejectAsync(486).AsTask());
        SipInviteOutcome outcome = await h.RunAsync(invite);
        Assert.Equal(486, outcome.StatusCode);
        Assert.Null(events.Terminated);

        TimeSpan rejectedAt = h.Clock.Elapsed;
        await h.RunUntilAsync(() => events.Terminated is not null, TimeSpan.FromSeconds(40));
        Assert.InRange(h.Clock.Elapsed - rejectedAt, TimeSpan.FromSeconds(31.9), TimeSpan.FromSeconds(32.1));
        Assert.Equal(SipSessionEndCause.RemoteReject, events.Terminated!.Cause);
        await Assert.ThrowsAsync<InvalidOperationException>(() => caller.RetryAsync().AsTask());
    }

    [Fact]
    public async Task Redirect_is_reported_with_its_contacts_and_not_followed()
    {
        await using var h = new SessionHarness();
        SessionNode alice = h.Alice();
        SessionNode bob = h.Bob();
        var aliceSdp = new TestDescriptions("alice");
        SipInviteSession caller = h.Call(alice, bob.Uri("bob"), aliceSdp);
        Task<SipInviteOutcome> invite = caller.InviteAsync().AsTask();
        await h.RunUntilAsync(() => bob.PendingInvites > 0);
        await h.RunAsync(bob.TakeInvite().RejectAsync(302, decorate: r =>
        {
            r.Headers.Add(SipHeaderNames.Contact, "<sip:carol@192.0.2.3>;q=0.7");
            r.Headers.Add(SipHeaderNames.Contact, "<sip:dave@192.0.2.4>");
        }).AsTask());
        SipInviteOutcome outcome = await h.RunAsync(invite);

        Assert.Equal(SipInviteOutcomeKind.Redirected, outcome.Kind);
        Assert.Equal(["sip:carol@192.0.2.3", "sip:dave@192.0.2.4"], outcome.Contacts.Select(c => c.Address!.Uri.ToString()));
        Assert.Equal(SipSessionEndCause.Redirected, outcome.Termination!.Cause);
        Assert.Single(h.Sent(SessionHarness.AliceEndPoint, "INVITE "));
        Assert.Equal("offer-failed InitialInvite 302", aliceSdp.Log[^1]);
    }

    [Fact]
    public async Task Early_media_answer_in_183_is_applied_as_a_preview_and_repeated_in_the_2xx()
    {
        await using var h = new SessionHarness();
        SessionNode alice = h.Alice();
        SessionNode bob = h.Bob();
        var aliceSdp = new TestDescriptions("alice");
        var bobSdp = new TestDescriptions("bob");
        SipInviteSession caller = h.Call(alice, bob.Uri("bob"), aliceSdp);
        var events = new EventRecorder(caller);
        Task<SipInviteOutcome> invite = caller.InviteAsync().AsTask();
        await h.RunUntilAsync(() => bob.PendingInvites > 0);
        SipInviteSession callee = h.Answer(bob.TakeInvite(), bobSdp);
        await h.RunAsync(callee.SendProvisionalAsync(183, includeBody: true).AsTask());
        await h.RunUntilAsync(() => events.OfType<SipSessionEvent.Provisional>().Count == 1);
        await h.RunAsync(callee.SendProvisionalAsync(183, includeBody: true).AsTask());
        await h.RunAsync(callee.AcceptAsync().AsTask());
        await h.RunAsync(invite);

        // The handler answered once; the 183s and the 2xx carry that answer byte for byte (RFC 6337 section 3.1).
        Assert.Single(bobSdp.Answered);
        string answer = bobSdp.Answered[0].Answer.GetText();
        List<SipResponse> responses = h.Sent(SessionHarness.BobEndPoint, "SIP/2.0 18").Concat(h.Sent(SessionHarness.BobEndPoint, "SIP/2.0 200"))
            .Select(p => (SipResponse)SessionHarness.Parse(p)).Where(r => r.CSeq.Method == SipMethod.Invite).ToList();
        Assert.Equal(3, responses.Count);
        Assert.All(responses, r => Assert.Equal(answer, r.GetBody()!.GetText()));

        // The caller applied the preview once (identical repeats are not passed again) and the 2xx changed nothing.
        Assert.Equal(["offer InitialInvite", "apply InitialInvite provisional " + callee.LocalParty.Tag], aliceSdp.Log);
        Assert.Equal(2, events.OfType<SipSessionEvent.Provisional>().Count);
        Assert.All(events.OfType<SipSessionEvent.Provisional>(), p => Assert.True(p.HasBody));
        h.AssertNoFaults();
    }

    [Fact]
    public async Task A_2xx_without_body_after_a_preview_answer_keeps_the_early_answer()
    {
        // SIPSorcery issue 414 at the session layer (design 8.12): the 2xx omits the SDP the 183 carried.
        await using var h = new SessionHarness();
        SessionNode alice = h.Alice();
        ScriptedPeer peer = h.Peer();
        var aliceSdp = new TestDescriptions("alice");
        SipInviteSession caller = h.Call(alice, peer.Uri(), aliceSdp);
        Task<SipInviteOutcome> invite = caller.InviteAsync().AsTask();
        await h.RunUntilAsync(() => peer.Requests("INVITE").Count > 0);
        ScriptedPeer.Received request = peer.Requests("INVITE")[0];
        peer.Send(request, peer.Respond(request, 183, body: TestDescriptions.Sdp("peer", 1)));
        await h.RunUntilAsync(() => aliceSdp.Applied.Count == 1);
        peer.Send(request, peer.Respond(request, 200));
        SipInviteOutcome outcome = await h.RunAsync(invite);
        await h.RunAsync(TimeSpan.FromSeconds(1));

        Assert.Equal(SipInviteOutcomeKind.Connected, outcome.Kind);
        Assert.Single(aliceSdp.Applied);
        Assert.True(aliceSdp.Applied[0].Context.Provisional);
        Assert.Empty(peer.Requests("BYE"));
        Assert.Single(peer.Requests("ACK"));
    }

    [Fact]
    public async Task BYE_in_the_early_dialog_gets_200_and_the_INVITE_487()
    {
        await using var h = new SessionHarness();
        ScriptedPeer peer = h.Peer();
        SessionNode bob = h.Bob();
        var bobSdp = new TestDescriptions("bob");
        peer.Send(SessionHarness.BobEndPoint, RawInvite(peer, "early-bye@192.0.2.9", TestDescriptions.Sdp("peer", 1)));
        await h.RunUntilAsync(() => bob.PendingInvites > 0);
        SipInviteSession callee = h.Answer(bob.TakeInvite(), bobSdp);
        await h.RunAsync(callee.SendProvisionalAsync(180).AsTask());
        await h.RunUntilAsync(() => peer.Responses(180).Count > 0);
        string toTag = peer.Responses(180)[0].Response.To.Tag!;

        peer.Send(SessionHarness.BobEndPoint, RawInDialog(peer, "BYE", 2, "early-bye@192.0.2.9", toTag));
        await h.RunUntilAsync(() => callee.State == SipInviteSessionState.Terminated);
        await h.RunUntilAsync(() => peer.Responses(487).Count > 0);
        Assert.Single(peer.All, r => r.Message is SipResponse { StatusCode: 200 } resp && resp.CSeq.Method == SipMethod.Bye);
        Assert.Equal(SipSessionEndCause.RemoteBye, callee.Termination!.Cause);
        await Assert.ThrowsAsync<SipSessionException>(() => callee.AcceptAsync().AsTask());
    }

    [Fact]
    public async Task UAS_retransmits_its_2xx_at_T1_doubling_to_T2_and_sends_BYE_at_64_T1_without_ACK()
    {
        await using var h = new SessionHarness(latency: TimeSpan.Zero);
        ScriptedPeer peer = h.Peer();
        SessionNode bob = h.Bob();
        peer.Send(SessionHarness.BobEndPoint, RawInvite(peer, "ack-timeout@192.0.2.9", TestDescriptions.Sdp("peer", 1)));
        await h.RunUntilAsync(() => bob.PendingInvites > 0);
        SipInviteSession callee = h.Answer(bob.TakeInvite(), new TestDescriptions("bob"));
        TimeSpan start = h.Clock.Elapsed;
        Task accept = callee.AcceptAsync().AsTask();
        await h.RunUntilAsync(() => accept.IsCompleted, TimeSpan.FromSeconds(40));

        SipSessionException failure = await Assert.ThrowsAsync<SipSessionException>(() => accept);
        Assert.Equal(SipSessionEndCause.AckTimeout, failure.Cause);
        double[] instants = h.Sent(SessionHarness.BobEndPoint, "SIP/2.0 200").Select(p => Math.Round((p.SentAt - start).TotalSeconds, 2)).ToArray();
        Assert.Equal([0, 0.5, 1.5, 3.5, 7.5, 11.5, 15.5, 19.5, 23.5, 27.5, 31.5], instants);
        SipLoopPacketAssert.Single(h.Sent(SessionHarness.BobEndPoint, "BYE "), out SipRequest bye);
        Assert.Equal("SIP;cause=408;text=\"ACK timeout\"", bye.Headers.Get(SipHeaderNames.Reason));
        Assert.InRange(h.Sent(SessionHarness.BobEndPoint, "BYE ")[0].SentAt - start, TimeSpan.FromSeconds(31.99), TimeSpan.FromSeconds(32.01));
    }

    [Fact]
    public async Task UAS_retransmits_its_2xx_over_TCP_too()
    {
        await using var h = new SessionHarness(latency: TimeSpan.Zero);
        SessionNode alice = h.Alice();
        SessionNode bob = h.Bob();
        // The caller's ACKs are lost: the callee keeps retransmitting on the reliable transport (decision 16).
        h.Network.DropRule = p => p.Text.StartsWith("ACK ", StringComparison.Ordinal);
        SipInviteSession caller = h.Call(alice, bob.Uri("bob", "tcp"), new TestDescriptions("alice"));
        Task<SipInviteOutcome> invite = caller.InviteAsync().AsTask();
        await h.RunUntilAsync(() => bob.PendingInvites > 0);
        SipInviteSession callee = h.Answer(bob.TakeInvite(), new TestDescriptions("bob"));
        Task accept = callee.AcceptAsync().AsTask();
        await h.RunAsync(invite);
        await h.RunAsync(TimeSpan.FromSeconds(4));
        IReadOnlyList<SipLoopPacket> oks = h.Sent(SessionHarness.BobEndPoint, "SIP/2.0 200");
        Assert.All(oks, p => Assert.Equal(SipTransportProtocol.Tcp, p.Protocol));
        Assert.True(oks.Count >= 4, "2xx count " + oks.Count);

        // Each retransmitted 2xx gets the cached ACK again (same branch, design 7.5).
        List<string?> branches = h.Sent(SessionHarness.AliceEndPoint, "ACK ").Select(p => SessionHarness.Parse(p).TopVia!.Branch).Distinct().ToList();
        Assert.Single(branches);
        Assert.False(accept.IsCompleted);
        h.Network.DropRule = null;
        await h.RunAsync(accept);
        Assert.Equal(SipInviteSessionState.Confirmed, callee.State);
    }

    [Fact]
    public async Task BYE_before_the_ACK_is_held_until_the_ACK_arrives()
    {
        await using var h = new SessionHarness(latency: TimeSpan.Zero);
        ScriptedPeer peer = h.Peer();
        SessionNode bob = h.Bob();
        peer.Send(SessionHarness.BobEndPoint, RawInvite(peer, "held-bye@192.0.2.9", TestDescriptions.Sdp("peer", 1)));
        await h.RunUntilAsync(() => bob.PendingInvites > 0);
        SipInviteSession callee = h.Answer(bob.TakeInvite(), new TestDescriptions("bob"));
        Task accept = callee.AcceptAsync().AsTask();
        await h.RunUntilAsync(() => peer.Responses(200).Count > 0);
        Task end = callee.EndAsync().AsTask();
        await h.RunAsync(TimeSpan.FromSeconds(2));
        Assert.Empty(h.Sent(SessionHarness.BobEndPoint, "BYE "));
        Assert.Equal(SipInviteSessionState.Connecting, callee.State);

        ScriptedPeer.Received ok = peer.Responses(200)[0];
        peer.Send(SessionHarness.BobEndPoint, RawAck(peer, "held-bye@192.0.2.9", ok.Response));
        await h.RunUntilAsync(() => h.Sent(SessionHarness.BobEndPoint, "BYE ").Count > 0);
        await h.RunAsync(accept);
        Assert.Equal(SipSessionEndCause.LocalBye, callee.Termination!.Cause);
        Assert.False(end.IsFaulted);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task Call_survives_loss_duplication_and_reordering(int seed)
    {
        await using var h = new SessionHarness(seed);
        h.Network.Impairment = new SipLoopImpairment(LossRate: 0.2, DuplicateRate: 0.2, ReorderRate: 0.2, Latency: TimeSpan.FromMilliseconds(20), ReorderDelay: TimeSpan.FromMilliseconds(60));
        (SipInviteSession caller, SipInviteSession callee, TestDescriptions aliceSdp, TestDescriptions bobSdp) = await EstablishAsync(h);
        SipModifyOutcome modify = await h.RunAsync(caller.ModifyAsync().AsTask());
        Assert.Equal(SipModifyOutcomeKind.Accepted, modify.Kind);
        await h.RunAsync(caller.EndAsync().AsTask());
        await h.RunUntilAsync(() => callee.State == SipInviteSessionState.Terminated);

        // Duplicates never reach the handlers twice.
        Assert.Equal(["offer InitialInvite", "apply InitialInvite " + callee.LocalParty.Tag, "offer Reinvite", "apply Reinvite " + callee.LocalParty.Tag], aliceSdp.Log);
        Assert.Equal(["answer InitialInvite", "answer Reinvite"], bobSdp.Log);
        h.AssertNoFaults();
    }

    [Fact]
    public async Task Digest_challenge_on_the_INVITE_is_answered_in_the_same_dialog_set()
    {
        await using var h = new SessionHarness();
        SessionNode alice = h.Alice();
        SessionNode bob = h.Bob();
        SipInviteSession caller = h.Call(alice, bob.Uri("bob"), new TestDescriptions("alice"), o => o with { Credentials = [new SipCredentials { UserName = "alice", Password = "secret" }] });
        Task<SipInviteOutcome> invite = caller.InviteAsync().AsTask();
        await h.RunUntilAsync(() => bob.PendingInvites > 0);
        SipIncomingInvite challenged = bob.TakeInvite();
        Assert.Null(challenged.Request.Headers.Get(SipHeaderNames.ProxyAuthorization));
        await h.RunAsync(challenged.RejectAsync(407, decorate: r => r.Headers.Set(SipHeaderNames.ProxyAuthenticate, "Digest realm=\"example.com\", nonce=\"abc123\", algorithm=MD5, qop=\"auth\"")).AsTask());
        await h.RunUntilAsync(() => bob.PendingInvites > 0);
        SipIncomingInvite authorized = bob.TakeInvite();
        Assert.Contains("username=\"alice\"", authorized.Request.Headers.Get(SipHeaderNames.ProxyAuthorization));
        Assert.Equal(challenged.Request.CSeq.Number + 1, authorized.Request.CSeq.Number);
        Assert.Equal(challenged.Request.From.Tag, authorized.Request.From.Tag);
        SipInviteSession callee = h.Answer(authorized, new TestDescriptions("bob"));
        await h.RunAsync(callee.AcceptAsync().AsTask());
        Assert.Equal(SipInviteOutcomeKind.Connected, (await h.RunAsync(invite)).Kind);

        // The ACK carries the INVITE's credentials (RFC 3261 section 22.1).
        await h.RunAsync(TimeSpan.FromMilliseconds(100));
        SipRequest ack = (SipRequest)SessionHarness.Parse(h.Sent(SessionHarness.AliceEndPoint, "ACK ")[^1]);
        Assert.Equal(authorized.Request.Headers.Get(SipHeaderNames.ProxyAuthorization), ack.Headers.Get(SipHeaderNames.ProxyAuthorization));
    }

    [Fact]
    public async Task INVITE_timeout_fails_the_attempt()
    {
        await using var h = new SessionHarness();
        SessionNode alice = h.Alice();
        h.Network.DropRule = p => p.Text.StartsWith("INVITE ", StringComparison.Ordinal);
        SipInviteSession caller = h.Call(alice, SipUri.Parse("sip:nobody@192.0.2.8"), new TestDescriptions("alice"));
        SipInviteOutcome outcome = await h.RunAsync(caller.InviteAsync().AsTask(), TimeSpan.FromSeconds(40));
        Assert.Equal(SipInviteOutcomeKind.Failed, outcome.Kind);
        Assert.Equal(408, outcome.StatusCode);
        Assert.Equal(SipSessionEndCause.Timeout, caller.Termination!.Cause);
    }

    internal static async Task<(SipInviteSession Caller, SipInviteSession Callee, TestDescriptions AliceSdp, TestDescriptions BobSdp)> EstablishAsync(
        SessionHarness h,
        TestDescriptions? aliceSdp = null,
        TestDescriptions? bobSdp = null,
        Func<SipInviteOptions, SipInviteOptions>? configure = null)
    {
        SessionNode alice = h.Alice();
        SessionNode bob = h.Bob();
        aliceSdp ??= new TestDescriptions("alice");
        bobSdp ??= new TestDescriptions("bob");
        SipInviteSession caller = h.Call(alice, bob.Uri("bob"), aliceSdp, configure);
        Task<SipInviteOutcome> invite = caller.InviteAsync().AsTask();
        await h.RunUntilAsync(() => bob.PendingInvites > 0);
        SipInviteSession callee = h.Answer(bob.TakeInvite(), bobSdp);
        Task accept = callee.AcceptAsync().AsTask();
        SipInviteOutcome outcome = await h.RunAsync(invite);
        Assert.Equal(SipInviteOutcomeKind.Connected, outcome.Kind);
        await h.RunAsync(accept);
        return (caller, callee, aliceSdp, bobSdp);
    }

    internal static string RawInvite(ScriptedPeer peer, string callId, string? sdp, uint cseq = 1, string fromTag = "peer-tag", params string[] extra)
    {
        var request = SipRequest.Create(
            SipMethod.Invite,
            SipUri.Parse("sip:bob@192.0.2.2:5060"),
            SipNameAddress.Parse("<sip:peer@example.com>;tag=" + fromTag),
            SipNameAddress.Parse("<sip:bob@example.com>"),
            callId,
            new SipCSeq(cseq, SipMethod.Invite));
        request.Headers.Insert(0, SipHeaderNames.Via, "SIP/2.0/UDP 192.0.2.9:5060;branch=z9hG4bK" + callId.GetHashCode().ToString("x") + cseq);
        request.Headers.Add(SipHeaderNames.Contact, "<" + peer.Uri() + ">");
        request.Headers.Set(SipHeaderNames.MaxForwards, "70");
        foreach (string header in extra)
        {
            int colon = header.IndexOf(':');
            request.Headers.Add(header[..colon], header[(colon + 1)..].Trim());
        }

        if (sdp is not null)
        {
            request.SetBody(SipBody.Sdp(sdp));
        }

        return request.ToString();
    }

    internal static string RawInDialog(ScriptedPeer peer, string method, uint cseq, string callId, string toTag, string? sdp = null, string fromTag = "peer-tag", params string[] extra)
    {
        var request = SipRequest.Create(
            SipMethod.Parse(method),
            SipUri.Parse("sip:bob@192.0.2.2:5060"),
            SipNameAddress.Parse("<sip:peer@example.com>;tag=" + fromTag),
            SipNameAddress.Parse("<sip:bob@example.com>;tag=" + toTag),
            callId,
            new SipCSeq(cseq, SipMethod.Parse(method)));
        request.Headers.Insert(0, SipHeaderNames.Via, "SIP/2.0/UDP 192.0.2.9:5060;branch=z9hG4bK" + method.ToLowerInvariant() + cseq + callId.GetHashCode().ToString("x"));
        request.Headers.Set(SipHeaderNames.MaxForwards, "70");
        if (method is "INVITE" or "UPDATE")
        {
            request.Headers.Add(SipHeaderNames.Contact, "<" + peer.Uri() + ">");
        }

        foreach (string header in extra)
        {
            int colon = header.IndexOf(':');
            request.Headers.Add(header[..colon], header[(colon + 1)..].Trim());
        }

        if (sdp is not null)
        {
            request.SetBody(SipBody.Sdp(sdp));
        }

        return request.ToString();
    }

    internal static string RawAck(ScriptedPeer peer, string callId, SipResponse ok, string? sdp = null)
    {
        var ack = SipRequest.Create(
            SipMethod.Ack,
            SipUri.Parse("sip:bob@192.0.2.2:5060"),
            ok.From,
            ok.To,
            callId,
            new SipCSeq(ok.CSeq.Number, SipMethod.Ack));
        ack.Headers.Insert(0, SipHeaderNames.Via, "SIP/2.0/UDP 192.0.2.9:5060;branch=z9hG4bKack" + ok.CSeq.Number + callId.GetHashCode().ToString("x"));
        ack.Headers.Set(SipHeaderNames.MaxForwards, "70");
        if (sdp is not null)
        {
            ack.SetBody(SipBody.Sdp(sdp));
        }

        return ack.ToString();
    }
}

/// <summary>Assertions on logged packets.</summary>
internal static class SipLoopPacketAssert
{
    public static void Single(IReadOnlyList<HPD.Media.Sip.Tests.Transport.SipLoopPacket> packets, out SipRequest request)
    {
        Assert.Single(packets);
        request = (SipRequest)SessionHarness.Parse(packets[0]);
    }
}
