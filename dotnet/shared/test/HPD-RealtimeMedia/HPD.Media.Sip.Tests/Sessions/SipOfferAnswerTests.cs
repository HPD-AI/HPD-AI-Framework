#nullable enable

using System.Text;

namespace HPD.Media.Sip.Tests.Sessions.Invite;

/// <summary>
/// The offer/answer state machine (RFC 3264, RFC 6337; design 8.2): body extraction and its 415/406 paths, the phase
/// bookkeeping, and every row of the design's offer/answer table end to end. The end-to-end cases port pjsip's
/// <c>pjsip/src/test/inv_offer_answer_test.c</c> scenario list (lines 825-1002) where it applies without 100rel
/// (the 100rel and early-UPDATE rows belong to the reliable provisional tests).
/// </summary>
public sealed class SipOfferAnswerTests
{
    private static readonly string[] Sdp = ["application/sdp"];

    // ---- extraction ----

    [Fact]
    public void Extracts_the_sdp_body_and_reports_none_for_an_empty_body()
    {
        SipRequest request = Request();
        Assert.True(SipOfferAnswerState.TryExtract(request, Sdp, out SipBody? none, out _, out _));
        Assert.Null(none);

        request.SetBody(SipBody.Sdp("v=0\r\n"));
        Assert.True(SipOfferAnswerState.TryExtract(request, Sdp, out SipBody? body, out _, out _));
        Assert.Equal("v=0\r\n", body!.GetText());
    }

    [Fact]
    public void Extracts_the_sdp_part_of_a_multipart_body()
    {
        // Carrier SIP-I: SDP plus ISUP (RFC 5621; RFC 4475 section 3.1.1.11 shape).
        SipRequest request = Request();
        string body =
            "--boundary1\r\nContent-Type: application/sdp\r\n\r\nv=0\r\no=x 1 1 IN IP4 a\r\n" +
            "\r\n--boundary1\r\nContent-Type: application/isup;version=itu-t92+\r\nContent-Disposition: signal;handling=optional\r\n\r\n\u0001\u0002\r\n" +
            "--boundary1--\r\n";
        request.SetBody(new SipBody("multipart/mixed;boundary=boundary1", Encoding.ASCII.GetBytes(body)));
        Assert.True(SipOfferAnswerState.TryExtract(request, Sdp, out SipBody? sdp, out _, out _));
        Assert.StartsWith("v=0", sdp!.GetText());
        Assert.Equal("application/sdp", sdp.ContentType);
    }

    [Fact]
    public void Unsupported_body_type_gets_415_with_Accept()
    {
        SipRequest request = Request();
        request.SetBody(new SipBody("application/isup", new byte[] { 1, 2 }));
        Assert.False(SipOfferAnswerState.TryExtract(request, Sdp, out _, out int status, out Action<SipResponse>? decorate));
        Assert.Equal(415, status);
        var response = new SipResponse(415);
        decorate!(response);
        Assert.Equal("application/sdp", response.Headers.Get(SipHeaderNames.Accept));
    }

    [Fact]
    public void Optional_unsupported_body_counts_as_no_body()
    {
        SipRequest request = Request();
        request.SetBody(new SipBody("application/isup", new byte[] { 1 }) { ContentDisposition = "signal;handling=optional" });
        Assert.True(SipOfferAnswerState.TryExtract(request, Sdp, out SipBody? body, out _, out _));
        Assert.Null(body);
    }

    [Fact]
    public void Content_encoding_other_than_identity_gets_415_with_Accept_Encoding()
    {
        SipRequest request = Request();
        request.SetBody(SipBody.Sdp("v=0\r\n"));
        request.Headers.Set(SipHeaderNames.ContentEncoding, "gzip");
        Assert.False(SipOfferAnswerState.TryExtract(request, Sdp, out _, out int status, out Action<SipResponse>? decorate));
        Assert.Equal(415, status);
        var response = new SipResponse(415);
        decorate!(response);
        Assert.Equal("identity", response.Headers.Get(SipHeaderNames.AcceptEncoding));
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("application/sdp", true)]
    [InlineData("application/*", true)]
    [InlineData("*/*", true)]
    [InlineData("text/plain", false)]
    public void Accept_header_decides_406(string? accept, bool accepted)
    {
        SipRequest request = Request();
        if (accept is not null)
        {
            request.Headers.Set(SipHeaderNames.Accept, accept);
        }

        Assert.Equal(accepted, SipOfferAnswerState.Accepts(request, Sdp));
    }

    // ---- phases ----

    [Fact]
    public void Phases_follow_RFC_3264_and_roll_back_on_failure()
    {
        var state = new SipOfferAnswerState();
        SipBody offer = SipBody.Sdp("offer1");
        SipBody preview = SipBody.Sdp("preview");
        SipBody answer = SipBody.Sdp("answer1");
        var context = new SipOfferContext(SipOfferKind.InitialInvite, null, null);
        state.BeginLocalOffer(context, offer);
        Assert.Equal(SipOfferAnswerPhase.LocalOffer, state.Phase);
        Assert.Throws<InvalidOperationException>(() => state.BeginLocalOffer(context, offer));
        Assert.Throws<InvalidOperationException>(() => state.RemoteOfferReceived(SipOfferKind.Reinvite, offer));
        state.PreviewAnswerReceived(preview);
        Assert.Equal(SipOfferAnswerPhase.ProvisionalAnswerReceived, state.Phase);
        state.AnswerReceived(answer, reliable: true);
        Assert.Equal(SipOfferAnswerPhase.Stable, state.Phase);
        Assert.True(state.NegotiatedReliably);
        Assert.Same(offer, state.LocalDescription);
        Assert.Same(answer, state.RemoteDescription);

        state.BeginLocalOffer(new SipOfferContext(SipOfferKind.Reinvite, null, null), SipBody.Sdp("offer2"));
        Assert.Equal(SipOfferKind.Reinvite, state.LocalOfferFailed()!.Kind);
        Assert.Same(offer, state.LocalDescription);
        Assert.Same(answer, state.RemoteDescription);

        state.RemoteOfferReceived(SipOfferKind.Update, SipBody.Sdp("remote"));
        state.PreviewAnswerSentInProvisional(SipBody.Sdp("mine"));
        Assert.Equal(SipOfferAnswerPhase.ProvisionalAnswerSent, state.Phase);
        state.RemoteOfferRejected();
        Assert.Equal(SipOfferAnswerPhase.Stable, state.Phase);
        Assert.Same(answer, state.RemoteDescription);
    }

    [Fact]
    public void Same_description_compares_type_and_bytes()
    {
        Assert.True(SipOfferAnswerState.SameDescription(SipBody.Sdp("a"), new SipBody("Application/SDP", Encoding.UTF8.GetBytes("a"))));
        Assert.False(SipOfferAnswerState.SameDescription(SipBody.Sdp("a"), SipBody.Sdp("b")));
        Assert.False(SipOfferAnswerState.SameDescription(SipBody.Sdp("a"), null));
        Assert.True(SipOfferAnswerState.SameDescription(null, null));
    }

    [Fact]
    public void Answer_result_validates_rejection_status()
    {
        Assert.Equal(488, SipAnswerResult.Reject().RejectStatus);
        Assert.False(SipAnswerResult.Reject().Accepted);
        Assert.True(SipAnswerResult.Accept(SipBody.Sdp("x")).Accepted);
        Assert.Throws<ArgumentOutOfRangeException>(() => SipAnswerResult.Reject(200));
        Assert.Throws<ArgumentException>(() => SipAnswerResult.Reject(488, "a\r\nb"));
    }

    // ---- end to end (pjsip inv_offer_answer_test.c scenarios and the design 8.2 table) ----

    [Fact]
    public async Task Standard_INVITE_with_offer()
    {
        // inv_offer_answer_test.c: "Standard INVITE with offer".
        await using var h = new SessionHarness();
        (SipInviteSession caller, SipInviteSession callee, TestDescriptions aliceSdp, TestDescriptions bobSdp) = await SipInviteSessionCallTests.EstablishAsync(h);
        Assert.Equal(aliceSdp.CreatedOffers[0].Offer.GetText(), bobSdp.Answered[0].Offer.GetText());
        Assert.Equal(bobSdp.Answered[0].Answer.GetText(), aliceSdp.Applied[0].Answer.GetText());
        Assert.False(aliceSdp.Applied[0].Context.Provisional);
        Assert.Equal(callee.LocalParty.Tag, aliceSdp.Applied[0].Context.RemoteTag);
        Assert.Empty(((SipRequest)SessionHarness.Parse(h.Sent(SessionHarness.AliceEndPoint, "ACK ")[0])).Body.ToArray());
    }

    [Fact]
    public async Task Standard_INVITE_with_offer_in_multipart()
    {
        // inv_offer_answer_test.c: "Standard INVITE with offer, with Multipart".
        await using var h = new SessionHarness();
        SessionNode alice = h.Alice();
        SessionNode bob = h.Bob();
        var bobSdp = new TestDescriptions("bob");
        SipInviteSession caller = h.Call(alice, bob.Uri("bob"), new TestDescriptions("alice"), o => o with { Decorate = WrapInMultipart });
        Task<SipInviteOutcome> invite = caller.InviteAsync().AsTask();
        await h.RunUntilAsync(() => bob.PendingInvites > 0);
        SipInviteSession callee = h.Answer(bob.TakeInvite(), bobSdp);
        await h.RunAsync(callee.AcceptAsync().AsTask());
        Assert.Equal(SipInviteOutcomeKind.Connected, (await h.RunAsync(invite)).Kind);
        Assert.StartsWith("v=0", bobSdp.Answered[0].Offer.GetText());
        Assert.Equal("application/sdp", bobSdp.Answered[0].Offer.ContentType);
    }

    [Fact]
    public async Task INVITE_with_no_offer_gets_the_offer_in_the_2xx_and_answers_in_the_ACK()
    {
        // inv_offer_answer_test.c: "INVITE with no offer" (delayed offer, third-party call control).
        await using var h = new SessionHarness();
        (SipInviteSession caller, SipInviteSession callee, TestDescriptions aliceSdp, TestDescriptions bobSdp) =
            await SipInviteSessionCallTests.EstablishAsync(h, configure: o => o with { OfferInInvite = false });
        Assert.Equal(["answer OfferInFinalResponse"], aliceSdp.Log);
        Assert.Equal(["offer OfferInFinalResponse", "apply OfferInFinalResponse " + caller.LocalParty.Tag], bobSdp.Log);
        SipRequest ack = (SipRequest)SessionHarness.Parse(h.Sent(SessionHarness.AliceEndPoint, "ACK ")[0]);
        Assert.Equal(aliceSdp.Answered[0].Answer.GetText(), ack.GetBody()!.GetText());
        Assert.Equal(SipInviteSessionState.Confirmed, callee.State);
    }

    [Fact]
    public async Task INVITE_with_no_offer_answered_in_a_multipart_ACK()
    {
        // inv_offer_answer_test.c: "INVITE with no offer, with Multipart" (the ACK's answer arrives in multipart/mixed).
        await using var h = new SessionHarness();
        ScriptedPeer peer = h.Peer();
        SessionNode bob = h.Bob();
        var bobSdp = new TestDescriptions("bob");
        const string callId = "mp-ack@192.0.2.9";
        peer.Send(SessionHarness.BobEndPoint, SipInviteSessionCallTests.RawInvite(peer, callId, null));
        await h.RunUntilAsync(() => bob.PendingInvites > 0);
        SipInviteSession callee = h.Answer(bob.TakeInvite(), bobSdp);
        Task accept = callee.AcceptAsync().AsTask();
        await h.RunUntilAsync(() => peer.Responses(200).Count > 0);
        SipResponse ok = peer.Responses(200)[0].Response;
        Assert.StartsWith("v=0", ok.GetBody()!.GetText());

        SipRequest ack = (SipRequest)SipMessageParser.Parse(Encoding.UTF8.GetBytes(SipInviteSessionCallTests.RawAck(peer, callId, ok, TestDescriptions.Sdp("peer", 1))), SipParseMode.Datagram).Message!;
        SipRequest writable = ack.Clone();
        WrapInMultipart(writable);
        peer.Send(SessionHarness.BobEndPoint, writable.ToString());
        await h.RunAsync(accept);
        Assert.Equal(["offer OfferInFinalResponse", "apply OfferInFinalResponse peer-tag"], bobSdp.Log);
    }

    [Fact]
    public async Task Offerless_reINVITE_gets_the_current_offer_in_the_2xx_and_the_answer_in_the_ACK()
    {
        // inv_offer_answer_test.c: "Offerless re-INVITE with NULL application offer" (pjua/sip_inv.c:6664-6708).
        await using var h = new SessionHarness();
        (SipInviteSession caller, SipInviteSession callee, TestDescriptions aliceSdp, TestDescriptions bobSdp) = await SipInviteSessionCallTests.EstablishAsync(h);
        var calleeEvents = new EventRecorder(callee);
        SipModifyOutcome outcome = await h.RunAsync(caller.ModifyAsync(new SipModifyOptions { WithOffer = false }).AsTask());
        await h.RunUntilAsync(() => calleeEvents.OfType<SipSessionEvent.RemoteModified>().Count > 0);

        Assert.Equal(SipModifyOutcomeKind.Accepted, outcome.Kind);
        Assert.Equal("answer OfferInFinalResponse", aliceSdp.Log[^1]);
        Assert.Equal(["offer OfferInFinalResponse", "apply OfferInFinalResponse " + caller.LocalParty.Tag], bobSdp.Log.Skip(1));
        SipRequest ack = (SipRequest)SessionHarness.Parse(h.Sent(SessionHarness.AliceEndPoint, "ACK ")[^1]);
        Assert.Equal(aliceSdp.Answered[^1].Answer.GetText(), ack.GetBody()!.GetText());
        Assert.Equal(SipOfferKind.OfferInFinalResponse, calleeEvents.OfType<SipSessionEvent.RemoteModified>()[0].Kind);
    }

    [Fact]
    public async Task ReINVITE_after_the_call_has_disconnected_is_refused()
    {
        // inv_offer_answer_test.c: "re-INVITE after the call has disconnected".
        await using var h = new SessionHarness();
        (SipInviteSession caller, SipInviteSession callee, _, _) = await SipInviteSessionCallTests.EstablishAsync(h);
        await h.RunAsync(callee.EndAsync().AsTask());
        await h.RunUntilAsync(() => caller.State == SipInviteSessionState.Terminated);
        SipModifyOutcome outcome = await h.RunAsync(caller.ModifyAsync().AsTask());
        Assert.Equal(SipModifyOutcomeKind.Terminated, outcome.Kind);
        Assert.Single(h.Sent(SessionHarness.AliceEndPoint, "INVITE "));
    }

    [Fact]
    public async Task ReINVITE_with_unknown_body_gets_415()
    {
        // inv_offer_answer_test.c "Re-INVITE with unknown body" answers with the active SDP under
        // PJSIP_INV_ACCEPT_UNKNOWN_BODY; the design (8.2) answers an unusable body 415 with Accept.
        await using var h = new SessionHarness();
        (SipInviteSession caller, SipInviteSession callee, TestDescriptions aliceSdp, TestDescriptions bobSdp) = await SipInviteSessionCallTests.EstablishAsync(h);
        await h.RunAsync(caller.ModifyAsync(new SipModifyOptions { WithOffer = false, Decorate = r => r.SetBody(new SipBody("application/isup", Encoding.ASCII.GetBytes("dummy"))) }).AsTask());
        SipResponse unsupported = (SipResponse)SessionHarness.Parse(h.Sent(SessionHarness.BobEndPoint, "SIP/2.0 415")[0]);
        Assert.Equal("application/sdp", unsupported.Headers.Get(SipHeaderNames.Accept));
        Assert.Equal(SipInviteSessionState.Confirmed, callee.State);
        Assert.Single(bobSdp.Log);
    }

    [Fact]
    public async Task ReINVITE_with_offer_is_answered_in_the_2xx_and_both_sides_record_it()
    {
        await using var h = new SessionHarness();
        (SipInviteSession caller, SipInviteSession callee, TestDescriptions aliceSdp, TestDescriptions bobSdp) = await SipInviteSessionCallTests.EstablishAsync(h);
        var calleeEvents = new EventRecorder(callee);
        SipModifyOutcome outcome = await h.RunAsync(caller.ModifyAsync().AsTask());
        await h.RunUntilAsync(() => calleeEvents.OfType<SipSessionEvent.RemoteModified>().Count > 0);
        Assert.Equal(SipModifyOutcomeKind.Accepted, outcome.Kind);
        Assert.Equal(["offer Reinvite", "apply Reinvite " + callee.LocalParty.Tag], aliceSdp.Log.Skip(2));
        Assert.Equal("answer Reinvite", bobSdp.Log[^1]);
        Assert.Equal(new SipSessionEvent.RemoteModified(SipOfferKind.Reinvite, true), calleeEvents.OfType<SipSessionEvent.RemoteModified>()[0]);
    }

    [Fact]
    public async Task Failed_reINVITE_rolls_back_and_keeps_the_session()
    {
        await using var h = new SessionHarness();
        var bobSdp = new TestDescriptions("bob");
        (SipInviteSession caller, SipInviteSession callee, TestDescriptions aliceSdp, _) = await SipInviteSessionCallTests.EstablishAsync(h, bobSdp: bobSdp);
        bobSdp.Answer = (_, context) => context.Kind == SipOfferKind.Reinvite ? SipAnswerResult.Reject(488, "305 bob \"Incompatible media format\"") : SipAnswerResult.Accept(SipBody.Sdp(TestDescriptions.Sdp("bob", 9)));
        SipModifyOutcome outcome = await h.RunAsync(caller.ModifyAsync().AsTask());

        Assert.Equal(SipModifyOutcomeKind.Rejected, outcome.Kind);
        Assert.Equal(488, outcome.StatusCode);
        Assert.Equal("305 bob \"Incompatible media format\"", outcome.Response!.Headers.Get(SipHeaderNames.Warning));
        Assert.Equal("offer-failed Reinvite 488", aliceSdp.Log[^1]);
        Assert.Single(aliceSdp.Failed);
        Assert.Equal(SipInviteSessionState.Confirmed, caller.State);
        Assert.Equal(SipInviteSessionState.Confirmed, callee.State);

        // The session goes on: a later modification works.
        bobSdp.Answer = null;
        Assert.Equal(SipModifyOutcomeKind.Accepted, (await h.RunAsync(caller.ModifyAsync().AsTask())).Kind);
    }

    [Fact]
    public async Task Unacceptable_answer_in_2xx_is_acknowledged_then_ended_with_BYE_488()
    {
        await using var h = new SessionHarness();
        var aliceSdp = new TestDescriptions("alice") { Apply = (_, _) => SipApplyResult.Reject("no common codec") };
        SessionNode alice = h.Alice();
        SessionNode bob = h.Bob();
        SipInviteSession caller = h.Call(alice, bob.Uri("bob"), aliceSdp);
        Task<SipInviteOutcome> invite = caller.InviteAsync().AsTask();
        await h.RunUntilAsync(() => bob.PendingInvites > 0);
        SipInviteSession callee = h.Answer(bob.TakeInvite(), new TestDescriptions("bob"));
        Task accept = callee.AcceptAsync().AsTask();
        SipInviteOutcome outcome = await h.RunAsync(invite);
        await h.RunUntilAsync(() => callee.State == SipInviteSessionState.Terminated);

        Assert.Equal(SipInviteOutcomeKind.Failed, outcome.Kind);
        Assert.Equal(SipSessionEndCause.OfferAnswerFailed, caller.Termination!.Cause);
        Assert.Single(h.Sent(SessionHarness.AliceEndPoint, "ACK "));
        SipLoopPacketAssert.Single(h.Sent(SessionHarness.AliceEndPoint, "BYE "), out SipRequest bye);
        Assert.Equal("SIP;cause=488;text=\"answer not acceptable\"", bye.Headers.Get(SipHeaderNames.Reason));
        Assert.Equal(SipSessionEndCause.RemoteBye, callee.Termination!.Cause);
    }

    [Fact]
    public async Task Missing_answer_in_the_ACK_ends_the_session_with_BYE_488()
    {
        await using var h = new SessionHarness();
        ScriptedPeer peer = h.Peer();
        SessionNode bob = h.Bob();
        var bobSdp = new TestDescriptions("bob");
        const string callId = "no-answer@192.0.2.9";
        peer.Send(SessionHarness.BobEndPoint, SipInviteSessionCallTests.RawInvite(peer, callId, null));
        await h.RunUntilAsync(() => bob.PendingInvites > 0);
        SipInviteSession callee = h.Answer(bob.TakeInvite(), bobSdp);
        Task accept = callee.AcceptAsync().AsTask();
        await h.RunUntilAsync(() => peer.Responses(200).Count > 0);
        peer.Send(SessionHarness.BobEndPoint, SipInviteSessionCallTests.RawAck(peer, callId, peer.Responses(200)[0].Response));
        await h.RunUntilAsync(() => accept.IsCompleted);

        SipSessionException failure = await Assert.ThrowsAsync<SipSessionException>(() => accept);
        Assert.Equal(SipSessionEndCause.OfferAnswerFailed, failure.Cause);
        Assert.Equal("offer-failed OfferInFinalResponse 0", bobSdp.Log[^1]);
        await h.RunUntilAsync(() => peer.Requests("BYE").Count > 0);
        Assert.Equal("SIP;cause=488;text=\"no answer in ACK\"", peer.Requests("BYE")[0].Request.Headers.Get(SipHeaderNames.Reason));
    }

    [Fact]
    public async Task Offer_the_callee_rejects_gets_488_with_Warning()
    {
        await using var h = new SessionHarness();
        SessionNode alice = h.Alice();
        SessionNode bob = h.Bob();
        var bobSdp = new TestDescriptions("bob") { Answer = (_, _) => SipAnswerResult.Reject(488, "304 bob \"Media type not available\"") };
        SipInviteSession caller = h.Call(alice, bob.Uri("bob"), new TestDescriptions("alice"));
        Task<SipInviteOutcome> invite = caller.InviteAsync().AsTask();
        await h.RunUntilAsync(() => bob.PendingInvites > 0);
        SipInviteSession callee = h.Answer(bob.TakeInvite(), bobSdp);
        Task accept = callee.AcceptAsync().AsTask();
        SipInviteOutcome outcome = await h.RunAsync(invite);
        await h.RunUntilAsync(() => accept.IsCompleted);
        Assert.Equal(488, outcome.StatusCode);
        Assert.Equal("304 bob \"Media type not available\"", outcome.Response!.Headers.Get(SipHeaderNames.Warning));
        Assert.Equal(SipSessionEndCause.LocalReject, (await Assert.ThrowsAsync<SipSessionException>(() => accept)).Cause);
    }

    [Fact]
    public async Task UPDATE_with_offer_in_the_confirmed_dialog_both_directions()
    {
        await using var h = new SessionHarness();
        (SipInviteSession caller, SipInviteSession callee, TestDescriptions aliceSdp, TestDescriptions bobSdp) = await SipInviteSessionCallTests.EstablishAsync(h);
        var update = new SipModifyOptions { Method = SipModifyMethod.Update };
        Assert.Equal(SipModifyOutcomeKind.Accepted, (await h.RunAsync(caller.ModifyAsync(update).AsTask())).Kind);
        Assert.Equal(SipModifyOutcomeKind.Accepted, (await h.RunAsync(callee.ModifyAsync(update).AsTask())).Kind);
        Assert.Equal(["offer Update", "apply Update " + callee.LocalParty.Tag, "answer Update"], aliceSdp.Log.Skip(2));
        Assert.Equal(["answer Update", "offer Update", "apply Update " + caller.LocalParty.Tag], bobSdp.Log.Skip(1));
        Assert.Empty(h.Sent(SessionHarness.AliceEndPoint, "ACK ").Skip(1));
    }

    [Fact]
    public async Task UPDATE_without_body_is_a_refresh()
    {
        await using var h = new SessionHarness();
        (SipInviteSession caller, SipInviteSession callee, TestDescriptions aliceSdp, TestDescriptions bobSdp) = await SipInviteSessionCallTests.EstablishAsync(h);
        var events = new EventRecorder(callee);
        Assert.Equal(SipModifyOutcomeKind.Accepted, (await h.RunAsync(caller.ModifyAsync(new SipModifyOptions { Method = SipModifyMethod.Update, WithOffer = false }).AsTask())).Kind);
        await h.RunUntilAsync(() => events.OfType<SipSessionEvent.RemoteModified>().Count > 0);
        Assert.Equal(new SipSessionEvent.RemoteModified(SipOfferKind.Update, false), events.OfType<SipSessionEvent.RemoteModified>()[0]);
        Assert.Equal(2, aliceSdp.Log.Count);
        Assert.Single(bobSdp.Log);
    }

    [Fact]
    public async Task UPDATE_in_an_early_dialog_without_a_reliable_exchange_is_refused()
    {
        await using var h = new SessionHarness();
        SessionNode alice = h.Alice();
        SessionNode bob = h.Bob();
        SipInviteSession caller = h.Call(alice, bob.Uri("bob"), new TestDescriptions("alice"));
        Task<SipInviteOutcome> invite = caller.InviteAsync().AsTask();
        await h.RunUntilAsync(() => bob.PendingInvites > 0);
        SipInviteSession callee = h.Answer(bob.TakeInvite(), new TestDescriptions("bob"));
        await h.RunAsync(callee.SendProvisionalAsync(183, includeBody: true).AsTask());
        await h.RunUntilAsync(() => caller.State == SipInviteSessionState.Early);

        // RFC 3311 section 5.1: an unreliable preview does not complete the exchange.
        await Assert.ThrowsAsync<InvalidOperationException>(() => caller.ModifyAsync(new SipModifyOptions { Method = SipModifyMethod.Update }).AsTask());
        await Assert.ThrowsAsync<InvalidOperationException>(() => callee.ModifyAsync(new SipModifyOptions { Method = SipModifyMethod.Update }).AsTask());
        await h.RunAsync(callee.AcceptAsync().AsTask());
        Assert.Equal(SipInviteOutcomeKind.Connected, (await h.RunAsync(invite)).Kind);
    }

    [Fact]
    public async Task Incoming_INVITE_with_unsupported_body_gets_415_and_with_excluding_Accept_406()
    {
        await using var h = new SessionHarness();
        ScriptedPeer peer = h.Peer();
        SessionNode bob = h.Bob();
        bob.OnInvite = invite => h.Answer(invite, new TestDescriptions("bob"));
        SipRequest isup = (SipRequest)SipMessageParser.Parse(Encoding.UTF8.GetBytes(SipInviteSessionCallTests.RawInvite(peer, "isup@192.0.2.9", null)), SipParseMode.Datagram).Message!;
        SipRequest withIsup = isup.Clone();
        withIsup.SetBody(new SipBody("application/isup", new byte[] { 1, 2, 3 }));
        peer.Send(SessionHarness.BobEndPoint, withIsup.ToString());
        peer.Send(SessionHarness.BobEndPoint, SipInviteSessionCallTests.RawInvite(peer, "accept@192.0.2.9", TestDescriptions.Sdp("peer", 1), extra: "Accept: text/plain"));
        await h.RunUntilAsync(() => peer.Responses(415).Count > 0 && peer.Responses(406).Count > 0);
        Assert.Equal("application/sdp", peer.Responses(415)[0].Response.Headers.Get(SipHeaderNames.Accept));
        Assert.Equal("isup@192.0.2.9", peer.Responses(415)[0].Response.CallId);
        Assert.Equal("accept@192.0.2.9", peer.Responses(406)[0].Response.CallId);
    }

    [Fact]
    public async Task Incoming_INVITE_requiring_an_unsupported_extension_gets_420()
    {
        await using var h = new SessionHarness();
        ScriptedPeer peer = h.Peer();
        SessionNode bob = h.Bob();
        peer.Send(SessionHarness.BobEndPoint, SipInviteSessionCallTests.RawInvite(peer, "require@192.0.2.9", TestDescriptions.Sdp("peer", 1), extra: "Require: foo, 100rel"));
        await h.RunUntilAsync(() => peer.Responses(420).Count > 0);
        Assert.Equal(["foo", "100rel"], peer.Responses(420)[0].Response.Headers.GetAll(SipHeaderNames.Unsupported));
        Assert.Equal(0, bob.PendingInvites);
    }

    private static SipRequest Request() =>
        SipRequest.Create(SipMethod.Invite, SipUri.Parse("sip:bob@example.com"), SipNameAddress.Parse("<sip:a@example.com>;tag=1"), SipNameAddress.Parse("<sip:bob@example.com>"), "c@x", new SipCSeq(1, SipMethod.Invite));

    private static void WrapInMultipart(SipMessage message)
    {
        if (message.GetBody() is not { } sdp)
        {
            return;
        }

        string text =
            "--mpboundary\r\nContent-Type: application/sdp\r\n\r\n" + sdp.GetText() +
            "\r\n--mpboundary\r\nContent-Type: text/plain\r\n\r\nhello\r\n--mpboundary--\r\n";
        message.SetBody(new SipBody("multipart/mixed;boundary=mpboundary", Encoding.ASCII.GetBytes(text)));
    }
}
