#nullable enable

namespace HPD.Media.Sip.Tests.Dialogs;

/// <summary>
/// User agent client dialogs, early dialogs, and forking (RFC 3261 sections 12.1.2, 12.3, 13.2.2.4; design section 7.1;
/// decision 24).
/// </summary>
public sealed class SipDialogUacTests
{
    private static Task<SipDialogResponseResult> Process(SipDialogSet set, SipResponse response) =>
        DialogTestHelpers.OnExecutorAsync(set.Executor, () => set.ProcessResponse(response));

    [Fact]
    public async Task Three_forks_ring_two_answer_the_first_2xx_wins()
    {
        // RFC 3261 section 12.2.1.2 / 13.2.2.4 and decision 24: every To tag is its own dialog; the first 2xx confirms its
        // dialog, a later 2xx on another fork is reported for ACK + BYE, and the remaining early dialog ends with the INVITE.
        await using var layer = new SipDialogLayer(new FakeTransactionLayer());
        var handler = new RecordingDialogHandler();
        SipRequest invite = DialogMessages.OutgoingInvite();
        SipDialogSet set = layer.CreateUacDialogSet(invite, handler);

        SipDialogResponseResult a = await Process(set, DialogMessages.IncomingResponse(invite, 180, "fork-a", "<sip:bob@192.0.2.1>"));
        SipDialogResponseResult b = await Process(set, DialogMessages.IncomingResponse(invite, 180, "fork-b", "<sip:bob@192.0.2.2>"));
        SipDialogResponseResult c = await Process(set, DialogMessages.IncomingResponse(invite, 183, "fork-c", "<sip:bob@192.0.2.3>"));
        Assert.All(new[] { a, b, c }, result => Assert.Equal(SipDialogResponseKind.EarlyCreated, result.Kind));
        Assert.Equal(3, set.EarlyDialogs.Count);
        Assert.Equal(3, layer.DialogCount);

        SipDialogResponseResult winA = await Process(set, DialogMessages.IncomingResponse(invite, 200, "fork-a", "<sip:bob@192.0.2.1>"));
        SipDialogResponseResult lateB = await Process(set, DialogMessages.IncomingResponse(invite, 200, "fork-b", "<sip:bob@192.0.2.2>"));
        SipDialogResponseResult againA = await Process(set, DialogMessages.IncomingResponse(invite, 200, "fork-a", "<sip:bob@192.0.2.1>"));

        Assert.Equal(SipDialogResponseKind.Confirmed, winA.Kind);
        Assert.Same(a.Dialog, winA.Dialog);
        Assert.Equal(SipDialogResponseKind.ForkConfirmed, lateB.Kind);
        Assert.Same(b.Dialog, lateB.Dialog);
        Assert.Equal(SipDialogState.Confirmed, lateB.Dialog!.State);
        Assert.Equal(SipDialogResponseKind.Retransmission, againA.Kind);
        Assert.Same(a.Dialog, set.ConfirmedDialog);
        Assert.Same(c.Dialog, Assert.Single(set.EarlyDialogs));

        // The INVITE transaction ends (Timer M): the fork that never answered is abandoned.
        await DialogTestHelpers.OnExecutorAsync(set.Executor, () => set.TerminateEarlyDialogs(SipDialogTerminationReason.ForkAbandoned));
        await DialogTestHelpers.FlushAsync(set.Executor);
        Assert.Equal(SipDialogState.Terminated, c.Dialog!.State);
        Assert.Equal(SipDialogTerminationReason.ForkAbandoned, c.Dialog.TerminationReason);
        Assert.Equal(SipDialogState.Confirmed, a.Dialog!.State);
        Assert.Contains("terminated fork-c ForkAbandoned", handler.Events);
    }

    [Fact]
    public async Task A_2xx_with_a_new_tag_creates_a_confirmed_dialog()
    {
        await using var layer = new SipDialogLayer(new FakeTransactionLayer());
        SipRequest invite = DialogMessages.OutgoingInvite(cseq: 4711);
        SipDialogSet set = layer.CreateUacDialogSet(invite, new RecordingDialogHandler());

        SipDialogResponseResult result = await Process(set, DialogMessages.IncomingResponse(invite, 200, "bob-tag", "<sip:bob@192.0.2.4>"));

        SipDialog dialog = result.Dialog!;
        Assert.Equal(SipDialogResponseKind.Confirmed, result.Kind);
        Assert.Equal(SipRole.Uac, dialog.Role);
        Assert.Equal(new SipDialogId(DialogMessages.CallId, "uac-tag", "bob-tag"), dialog.Id);
        Assert.Equal(4711u, dialog.LocalCSeq);
        Assert.Null(dialog.RemoteCSeq);
        Assert.Equal("sip:bob@192.0.2.4", dialog.RemoteTarget.ToString());
        Assert.Equal("Alice", dialog.LocalParty.DisplayName);
        Assert.Equal("bob-tag", dialog.RemoteParty.Tag);
        Assert.Equal(4712u, dialog.CreateRequest(SipMethod.Bye).CSeq.Number);
    }

    [Fact]
    public async Task Route_set_follows_provisionals_and_freezes_at_the_2xx()
    {
        // RFC 3261 section 13.2.2.4 (the route set is recomputed from the 2xx); pj/sip_dialog.c:2229-2340 (recomputed from each
        // provisional, frozen at the 2xx).
        await using var layer = new SipDialogLayer(new FakeTransactionLayer());
        SipRequest invite = DialogMessages.OutgoingInvite();
        SipDialogSet set = layer.CreateUacDialogSet(invite, new RecordingDialogHandler());

        SipDialog dialog = (await Process(set, DialogMessages.IncomingResponse(invite, 180, "b", "<sip:bob@192.0.2.4>", "Record-Route: <sip:early.example.com;lr>"))).Dialog!;
        Assert.Equal(["sip:early.example.com;lr"], dialog.RouteSet.Select(route => route.Uri.ToString()));
        Assert.False(dialog.RouteSetFrozen);

        await Process(set, DialogMessages.IncomingResponse(invite, 200, "b", "<sip:bob@192.0.2.5>", "Record-Route: <sip:p2.example.com;lr>, <sip:p1.example.com;lr>"));
        Assert.Equal(["sip:p1.example.com;lr", "sip:p2.example.com;lr"], dialog.RouteSet.Select(route => route.Uri.ToString()));
        Assert.True(dialog.RouteSetFrozen);
        Assert.Equal("sip:bob@192.0.2.5", dialog.RemoteTarget.ToString());

        // A retransmitted 2xx with a different Record-Route does not change the frozen route set.
        await Process(set, DialogMessages.IncomingResponse(invite, 200, "b", "<sip:bob@192.0.2.5>", "Record-Route: <sip:attacker.example.com;lr>"));
        Assert.Equal(["sip:p1.example.com;lr", "sip:p2.example.com;lr"], dialog.RouteSet.Select(route => route.Uri.ToString()));
    }

    [Fact]
    public async Task Remote_target_follows_the_contact_of_each_provisional()
    {
        // pj/sip_dialog.c:2389-2440: the early dialog's target follows each 1xx so that PRACK reaches the right place.
        await using var layer = new SipDialogLayer(new FakeTransactionLayer());
        SipRequest invite = DialogMessages.OutgoingInvite();
        SipDialogSet set = layer.CreateUacDialogSet(invite, new RecordingDialogHandler());

        SipDialog dialog = (await Process(set, DialogMessages.IncomingResponse(invite, 180, "b", "<sip:bob@192.0.2.4>"))).Dialog!;
        SipDialogResponseResult update = await Process(set, DialogMessages.IncomingResponse(invite, 183, "b", "<sip:bob@192.0.2.9:5080>"));

        Assert.Equal(SipDialogResponseKind.EarlyUpdated, update.Kind);
        Assert.Equal("sip:bob@192.0.2.9:5080", dialog.RemoteTarget.ToString());
        Assert.Equal("sip:bob@192.0.2.9:5080", dialog.CreateRequest(SipMethod.Prack).RequestUri.ToString());
    }

    [Fact]
    public async Task Trying_untagged_provisionals_and_older_attempts_create_nothing()
    {
        await using var layer = new SipDialogLayer(new FakeTransactionLayer());
        SipRequest invite = DialogMessages.OutgoingInvite(cseq: 1);
        SipDialogSet set = layer.CreateUacDialogSet(invite, new RecordingDialogHandler());

        Assert.Equal(SipDialogResponseKind.Ignored, (await Process(set, DialogMessages.IncomingResponse(invite, 100, null))).Kind);
        Assert.Equal(SipDialogResponseKind.Ignored, (await Process(set, DialogMessages.IncomingResponse(invite, 180, null, "<sip:bob@192.0.2.4>"))).Kind);

        // A digest retry raises the CSeq (RFC 3261 section 22.2); responses to the first attempt are then stale.
        SipRequest retry = DialogMessages.OutgoingInvite(cseq: 2);
        set.UpdateRequest(retry);
        Assert.Equal(SipDialogResponseKind.Ignored, (await Process(set, DialogMessages.IncomingResponse(invite, 180, "b", "<sip:bob@192.0.2.4>"))).Kind);
        SipDialogResponseResult current = await Process(set, DialogMessages.IncomingResponse(retry, 180, "b", "<sip:bob@192.0.2.4>"));
        Assert.Equal(SipDialogResponseKind.EarlyCreated, current.Kind);
        Assert.Equal(2u, current.Dialog!.LocalCSeq);
        Assert.DoesNotContain(set.Dialogs, dialog => dialog.Id.RemoteTag is null);

        Assert.Throws<ArgumentException>(() => set.UpdateRequest(DialogMessages.OutgoingInvite(cseq: 2)));
        Assert.Throws<ArgumentException>(() => set.UpdateRequest(DialogMessages.OutgoingInvite(cseq: 3, localTag: "other")));
    }

    [Fact]
    public async Task Failure_response_terminates_every_early_dialog()
    {
        // RFC 3261 section 12.3: a non-2xx final terminates the early dialogs of the request.
        await using var layer = new SipDialogLayer(new FakeTransactionLayer());
        var handler = new RecordingDialogHandler();
        SipRequest invite = DialogMessages.OutgoingInvite();
        SipDialogSet set = layer.CreateUacDialogSet(invite, handler);
        SipDialog a = (await Process(set, DialogMessages.IncomingResponse(invite, 180, "a", "<sip:a@192.0.2.1>"))).Dialog!;
        SipDialog b = (await Process(set, DialogMessages.IncomingResponse(invite, 183, "b", "<sip:b@192.0.2.2>"))).Dialog!;

        SipDialogResponseResult failed = await Process(set, DialogMessages.IncomingResponse(invite, 486, "b"));
        await DialogTestHelpers.FlushAsync(set.Executor);

        Assert.Equal(SipDialogResponseKind.Failed, failed.Kind);
        Assert.Equal(SipDialogState.Terminated, a.State);
        Assert.Equal(SipDialogState.Terminated, b.State);
        Assert.Equal(SipDialogTerminationReason.Rejected, a.TerminationReason);
        Assert.Equal(2, handler.Terminations.Count);
    }

    [Fact]
    public async Task Response_without_to_tag_from_an_rfc2543_peer_creates_a_dialog_with_a_null_remote_tag()
    {
        await using var layer = new SipDialogLayer(new FakeTransactionLayer());
        SipRequest invite = DialogMessages.OutgoingInvite();
        SipDialogSet set = layer.CreateUacDialogSet(invite, new RecordingDialogHandler());

        SipDialog dialog = (await Process(set, DialogMessages.IncomingResponse(invite, 200, null, "<sip:bob@192.0.2.4>"))).Dialog!;
        SipRequest bye = dialog.CreateRequest(SipMethod.Bye);

        Assert.Null(dialog.Id.RemoteTag);
        Assert.Null(bye.To.Tag);
        Assert.Same(dialog, layer.FindDialog(new SipDialogId(DialogMessages.CallId, "uac-tag", null)));
    }

    [Fact]
    public async Task Response_without_contact_keeps_the_request_uri_as_target()
    {
        await using var layer = new SipDialogLayer(new FakeTransactionLayer());
        SipRequest invite = DialogMessages.OutgoingInvite("sip:bob@biloxi.com");
        SipDialogSet set = layer.CreateUacDialogSet(invite, new RecordingDialogHandler());

        SipDialog dialog = (await Process(set, DialogMessages.IncomingResponse(invite, 180, "b"))).Dialog!;

        Assert.Equal("sip:bob@biloxi.com", dialog.RemoteTarget.ToString());
    }

    [Theory]
    [InlineData("sips:bob@biloxi.com", SipTransportProtocol.Tls, true)]
    [InlineData("sip:bob@biloxi.com", SipTransportProtocol.Tls, false)]
    [InlineData("sips:bob@biloxi.com", SipTransportProtocol.Udp, false)]
    public async Task Secure_flag_needs_tls_and_a_sips_request_uri(string requestUri, SipTransportProtocol protocol, bool secure)
    {
        // RFC 3261 section 12.1.2.
        await using var layer = new SipDialogLayer(new FakeTransactionLayer());
        SipRequest invite = DialogMessages.OutgoingInvite(requestUri, contact: "sips:alice@pc33.atlanta.com");
        SipDialogSet set = layer.CreateUacDialogSet(invite, new RecordingDialogHandler());
        SipTransportInfo transport = protocol == SipTransportProtocol.Tls ? DialogMessages.Tls : DialogMessages.Udp;

        SipDialog dialog = (await Process(set, DialogMessages.IncomingResponse(invite, 200, "b", "<sips:bob@192.0.2.4>", transport: transport))).Dialog!;

        Assert.Equal(secure, dialog.Secure);
    }

    [Fact]
    public async Task Forked_2xx_after_the_transaction_ended_reaches_the_handler_through_the_layer()
    {
        // Decision 24: a 2xx from a new fork after Timer M arrives as an unmatched response; the layer creates the fork's
        // dialog and hands it to the session for ACK + BYE. A retransmitted 2xx of the winner is reported for the cached ACK.
        var transactions = new FakeTransactionLayer();
        await using var layer = new SipDialogLayer(transactions);
        var handler = new RecordingDialogHandler();
        SipRequest invite = DialogMessages.OutgoingInvite();
        SipDialogSet set = layer.CreateUacDialogSet(invite, handler);
        await Process(set, DialogMessages.IncomingResponse(invite, 200, "winner", "<sip:w@192.0.2.1>"));

        Assert.True(layer.OnUnmatchedResponse(DialogMessages.IncomingResponse(invite, 200, "late", "<sip:l@192.0.2.2>")));
        Assert.True(layer.OnUnmatchedResponse(DialogMessages.IncomingResponse(invite, 200, "winner", "<sip:w@192.0.2.1>")));
        await DialogTestHelpers.FlushAsync(set.Executor);

        (SipDialogResponseResult Result, SipResponse Response)[] unmatched = handler.Unmatched.ToArray();
        Assert.Equal(SipDialogResponseKind.ForkConfirmed, unmatched[0].Result.Kind);
        Assert.Equal("late", unmatched[0].Result.Dialog!.Id.RemoteTag);
        Assert.Equal(SipDialogResponseKind.Retransmission, unmatched[1].Result.Kind);
        Assert.Equal("winner", unmatched[1].Result.Dialog!.Id.RemoteTag);

        // The session acknowledges and ends the late fork through its dialog.
        SipDialog late = unmatched[0].Result.Dialog!;
        SipRequest ack = late.CreateAck(invite.CSeq.Number, invite);
        await late.SendAckAsync(ack, CancellationToken.None);
        Assert.Equal("sip:l@192.0.2.2", transactions.Acks[0].Ack.RequestUri.ToString());
        Assert.Equal(invite.CSeq.Number, transactions.Acks[0].Ack.CSeq.Number);
        Assert.Equal(SipMethod.Ack, transactions.Acks[0].Ack.CSeq.Method);
    }

    [Fact]
    public async Task Unmatched_responses_for_unknown_sets_or_unknown_in_dialog_tags_are_refused()
    {
        await using var layer = new SipDialogLayer(new FakeTransactionLayer());
        SipRequest invite = DialogMessages.OutgoingInvite();
        SipDialogSet set = layer.CreateUacDialogSet(invite, new RecordingDialogHandler());

        Assert.False(layer.OnUnmatchedResponse(DialogMessages.IncomingResponse(DialogMessages.OutgoingInvite(localTag: "nobody"), 200, "x", "<sip:x@192.0.2.1>")));

        // A response to some other request (not the dialog-creating one) for a tag with no dialog.
        SipRequest info = DialogMessages.OutgoingInvite(cseq: 900);
        Assert.False(layer.OnUnmatchedResponse(DialogMessages.IncomingResponse(info, 200, "unknown", "<sip:x@192.0.2.1>")));
        Assert.Empty(set.Dialogs);
    }

    [Fact]
    public async Task Set_creation_is_validated()
    {
        await using var layer = new SipDialogLayer(new FakeTransactionLayer(), new SipDialogLayerOptions { MaxDialogs = 1 });
        var handler = new RecordingDialogHandler();
        SipRequest noTag = DialogMessages.OutgoingInvite();
        noTag.Headers.Set(SipHeaderNames.From, "<sip:alice@atlanta.com>");
        SipRequest noContact = DialogMessages.OutgoingInvite();
        noContact.Headers.Remove(SipHeaderNames.Contact);
        SipRequest options = SipRequest.Create(SipMethod.Options, SipUri.Parse("sip:bob@biloxi.com"), SipNameAddress.Parse("<sip:a@a.com>;tag=1"), SipNameAddress.Parse("<sip:b@b.com>"), "x@y", new SipCSeq(1, SipMethod.Options));

        Assert.Throws<ArgumentException>(() => layer.CreateUacDialogSet(noTag, handler));
        Assert.Throws<ArgumentException>(() => layer.CreateUacDialogSet(noContact, handler));
        Assert.Throws<ArgumentException>(() => layer.CreateUacDialogSet(options, handler));

        SipDialogSet set = layer.CreateUacDialogSet(DialogMessages.OutgoingInvite(), handler);
        Assert.Throws<InvalidOperationException>(() => layer.CreateUacDialogSet(DialogMessages.OutgoingInvite(), handler));

        // Over the dialog limit, a forked provisional creates nothing, but a 2xx still gets its dialog (to be acknowledged).
        SipRequest invite = set.Request;
        await Process(set, DialogMessages.IncomingResponse(invite, 180, "a", "<sip:a@192.0.2.1>"));
        Assert.Equal(SipDialogResponseKind.Ignored, (await Process(set, DialogMessages.IncomingResponse(invite, 180, "b", "<sip:b@192.0.2.2>"))).Kind);
        Assert.Equal(SipDialogResponseKind.Confirmed, (await Process(set, DialogMessages.IncomingResponse(invite, 200, "c", "<sip:c@192.0.2.3>"))).Kind);
    }
}
