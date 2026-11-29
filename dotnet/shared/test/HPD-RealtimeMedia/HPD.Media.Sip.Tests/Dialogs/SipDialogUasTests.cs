#nullable enable

namespace HPD.Media.Sip.Tests.Dialogs;

/// <summary>User agent server dialogs (RFC 3261 sections 12.1.1, 12.2.1.1, 13.3.1; design section 7.1).</summary>
public sealed class SipDialogUasTests
{
    [Fact]
    public async Task Dialog_state_comes_from_the_request_and_the_response()
    {
        await using var layer = new SipDialogLayer(new FakeTransactionLayer());
        var handler = new RecordingDialogHandler();
        SipRequest invite = DialogMessages.IncomingInvite(recordRoute: "Record-Route: <sip:p2.example.com;lr>\nRecord-Route: <sip:p1.example.com;lr>");

        (SipDialog dialog, _) = DialogTestHelpers.CreateUasDialog(layer, handler, invite);

        Assert.Equal(SipRole.Uas, dialog.Role);
        Assert.Equal(SipDialogState.Confirmed, dialog.State);
        Assert.Equal(new SipDialogId(DialogMessages.CallId, "uas-tag", "1928301774"), dialog.Id);
        Assert.Equal("sip:alice@pc33.atlanta.com", dialog.RemoteTarget.ToString());
        Assert.Equal(["sip:p2.example.com;lr", "sip:p1.example.com;lr"], dialog.RouteSet.Select(route => route.Uri.ToString()));
        Assert.Equal(314159u, dialog.RemoteCSeq);
        Assert.Equal(0u, dialog.LocalCSeq);
        Assert.Equal("uas-tag", dialog.LocalParty.Tag);
        Assert.Equal("sip:bob@biloxi.com", dialog.LocalParty.Uri.ToString());
        Assert.Equal("1928301774", dialog.RemoteParty.Tag);
        Assert.Equal("Alice", dialog.RemoteParty.DisplayName);
        Assert.False(dialog.Secure);
        Assert.Equal(1, layer.DialogCount);
    }

    [Fact]
    public async Task Provisional_creates_an_early_dialog_that_the_2xx_confirms_and_a_failure_terminates()
    {
        await using var layer = new SipDialogLayer(new FakeTransactionLayer());
        var handler = new RecordingDialogHandler();
        (SipDialog dialog, FakeServerTransaction server) = DialogTestHelpers.CreateUasDialog(layer, handler, status: 180);
        Assert.Equal(SipDialogState.Early, dialog.State);

        await dialog.SendResponseAsync(server, server.CreateResponse(183), CancellationToken.None);
        Assert.Equal(SipDialogState.Early, dialog.State);
        await dialog.SendResponseAsync(server, server.CreateResponse(200), CancellationToken.None);
        Assert.Equal(SipDialogState.Confirmed, dialog.State);

        (SipDialog rejected, FakeServerTransaction other) = DialogTestHelpers.CreateUasDialog(
            layer, handler, DialogMessages.IncomingInvite(fromTag: "other-caller"), status: 180, toTag: "other-local");
        await rejected.SendResponseAsync(other, other.CreateResponse(486), CancellationToken.None);
        Assert.Equal(SipDialogState.Terminated, rejected.State);
        Assert.Equal(SipDialogTerminationReason.Rejected, rejected.TerminationReason);
        await DialogTestHelpers.FlushAsync(rejected.Executor);
        Assert.Contains(handler.Terminations, entry => entry.Dialog == rejected && entry.Reason == SipDialogTerminationReason.Rejected);
    }

    [Fact]
    public async Task Calling_again_for_the_same_transaction_returns_the_same_dialog()
    {
        await using var layer = new SipDialogLayer(new FakeTransactionLayer());
        var handler = new RecordingDialogHandler();
        (SipDialog dialog, FakeServerTransaction server) = DialogTestHelpers.CreateUasDialog(layer, handler, status: 180);
        SipResponse ok = server.CreateResponse(200);
        ok.Headers.Add(SipHeaderNames.Contact, "<sip:bob@192.0.2.4>");

        Assert.True(layer.TryCreateUasDialog(server, ok, handler, null, out SipDialog? again, out _));

        Assert.Same(dialog, again);
        Assert.Equal(1, layer.DialogCount);
    }

    [Theory]
    [InlineData("")]
    [InlineData("<tel:+15551234567>")]
    [InlineData("*")]
    public async Task Request_without_a_sip_contact_is_refused_with_400(string contact)
    {
        // pj/sip_dialog.c:515-538; sg/dialog_ua.go:24-95.
        await using var layer = new SipDialogLayer(new FakeTransactionLayer());
        var server = new FakeServerTransaction(DialogMessages.IncomingInvite(contact: contact));
        SipResponse ok = server.CreateResponse(200);
        ok.Headers.Add(SipHeaderNames.Contact, "<sip:bob@192.0.2.4>");

        Assert.False(layer.TryCreateUasDialog(server, ok, new RecordingDialogHandler(), null, out _, out int status));

        Assert.Equal(400, status);
        Assert.Equal(0, layer.DialogSetCount);
    }

    [Fact]
    public async Task Request_with_a_non_sip_record_route_is_refused_with_400()
    {
        await using var layer = new SipDialogLayer(new FakeTransactionLayer());
        var server = new FakeServerTransaction(DialogMessages.IncomingInvite(recordRoute: "Record-Route: <tel:+1555>"));
        SipResponse ok = server.CreateResponse(200);
        ok.Headers.Add(SipHeaderNames.Contact, "<sip:bob@192.0.2.4>");

        Assert.False(layer.TryCreateUasDialog(server, ok, new RecordingDialogHandler(), null, out _, out int status));
        Assert.Equal(400, status);
    }

    [Fact]
    public async Task Dialog_limit_gives_503()
    {
        await using var layer = new SipDialogLayer(new FakeTransactionLayer(), new SipDialogLayerOptions { MaxDialogs = 1 });
        var handler = new RecordingDialogHandler();
        DialogTestHelpers.CreateUasDialog(layer, handler);
        var server = new FakeServerTransaction(DialogMessages.IncomingInvite(fromTag: "second"), toTag: "second-local");
        SipResponse ok = server.CreateResponse(200);
        ok.Headers.Add(SipHeaderNames.Contact, "<sip:bob@192.0.2.4>");

        Assert.False(layer.TryCreateUasDialog(server, ok, handler, null, out _, out int status));
        Assert.Equal(503, status);
    }

    [Fact]
    public async Task Misuse_is_an_argument_error()
    {
        await using var layer = new SipDialogLayer(new FakeTransactionLayer());
        var handler = new RecordingDialogHandler();
        var server = new FakeServerTransaction(DialogMessages.IncomingInvite());
        SipResponse trying = server.CreateResponse(100);
        SipResponse busy = server.CreateResponse(486);
        SipResponse noContact = server.CreateResponse(200);
        var options = new FakeServerTransaction(DialogMessages.IncomingInDialog("OPTIONS", 1));

        Assert.Throws<ArgumentException>(() => layer.TryCreateUasDialog(server, trying, handler, null, out _, out _));
        Assert.Throws<ArgumentException>(() => layer.TryCreateUasDialog(server, busy, handler, null, out _, out _));
        Assert.Throws<ArgumentException>(() => layer.TryCreateUasDialog(server, noContact, handler, null, out _, out _));
        Assert.Throws<ArgumentException>(() => layer.TryCreateUasDialog(options, options.CreateResponse(200), handler, null, out _, out _));
    }

    [Theory]
    [InlineData(SipTransportProtocol.Tls, "sips:bob@biloxi.com", true)]
    [InlineData(SipTransportProtocol.Tls, "sip:bob@biloxi.com", false)]
    [InlineData(SipTransportProtocol.Udp, "sips:bob@biloxi.com", false)]
    public async Task Secure_flag_needs_tls_and_a_sips_request_uri(SipTransportProtocol protocol, string requestUri, bool secure)
    {
        // RFC 3261 section 12.1.1; pj/sip_dialog.c:558.
        await using var layer = new SipDialogLayer(new FakeTransactionLayer());
        SipTransportInfo source = protocol == SipTransportProtocol.Tls ? DialogMessages.Tls : DialogMessages.Udp;
        SipRequest invite = DialogMessages.IncomingInvite(requestUri: requestUri, contact: "<sips:alice@pc33.atlanta.com>", transport: source);

        (SipDialog dialog, _) = DialogTestHelpers.CreateUasDialog(layer, new RecordingDialogHandler(), invite, localContact: "<sips:bob@192.0.2.4>", source: source);

        Assert.Equal(secure, dialog.Secure);
    }

    [Fact]
    public async Task Responses_get_the_local_tag_contact_and_the_requests_record_route()
    {
        // RFC 3261 section 12.1.1: the UAS copies Record-Route into dialog-establishing responses, in order, and adds Contact
        // (pj/sip_dialog.c:1546-1616, pj/sip_util.c:546-556).
        await using var layer = new SipDialogLayer(new FakeTransactionLayer());
        SipRequest invite = DialogMessages.IncomingInvite(recordRoute: "Record-Route: <sip:p2.example.com;lr>, <sip:p1.example.com;lr;ftag=1>");
        (SipDialog dialog, FakeServerTransaction server) = DialogTestHelpers.CreateUasDialog(layer, new RecordingDialogHandler(), invite, status: 180);

        SipResponse ringing = SipResponse.Create(invite, 180);
        await dialog.SendResponseAsync(server, ringing, CancellationToken.None);

        Assert.Equal("uas-tag", ringing.To.Tag);
        Assert.Equal("sip:bob@192.0.2.4", ringing.Contact[0].Address!.Uri.ToString());
        Assert.Equal(["<sip:p2.example.com;lr>", "<sip:p1.example.com;lr;ftag=1>"], ringing.Headers.GetAll(SipHeaderNames.RecordRoute));

        SipResponse wrongTag = SipResponse.Create(invite, 200);
        wrongTag.Headers.Set(SipHeaderNames.To, wrongTag.To.WithTag("someone-else").ToString());
        await Assert.ThrowsAsync<ArgumentException>(async () => await dialog.SendResponseAsync(server, wrongTag, CancellationToken.None));
    }

    [Fact]
    public async Task First_local_request_picks_a_random_cseq_then_counts_up_by_one()
    {
        // RFC 3261 section 12.1.1: the UAS local sequence number starts empty; section 12.2.1.1 / 8.1.1.5: an initial value
        // below 2^31 is chosen, then each request adds one.
        await using var layer = new SipDialogLayer(new FakeTransactionLayer());
        (SipDialog dialog, _) = DialogTestHelpers.CreateUasDialog(layer, new RecordingDialogHandler());

        SipRequest first = dialog.CreateRequest(SipMethod.Info);
        SipRequest second = dialog.CreateRequest(SipMethod.Bye);

        Assert.InRange(first.CSeq.Number, 1u, (uint)int.MaxValue);
        Assert.Equal(first.CSeq.Number + 1, second.CSeq.Number);
        Assert.Equal(second.CSeq.Number, dialog.LocalCSeq);
        Assert.Equal(SipMethod.Bye, second.CSeq.Method);
    }

    [Fact]
    public async Task In_dialog_request_follows_rfc3261_12_2_1_1()
    {
        await using var layer = new SipDialogLayer(new FakeTransactionLayer());
        SipRequest invite = DialogMessages.IncomingInvite(recordRoute: "Record-Route: <sip:p1.example.com;lr>");
        (SipDialog dialog, _) = DialogTestHelpers.CreateUasDialog(layer, new RecordingDialogHandler(), invite);

        SipRequest bye = dialog.CreateRequest(SipMethod.Bye);
        SipRequest update = dialog.CreateRequest(SipMethod.Update);

        Assert.Equal("sip:alice@pc33.atlanta.com", bye.RequestUri.ToString());
        Assert.Equal(["sip:p1.example.com;lr"], bye.Route.Select(route => route.Uri.ToString()));
        Assert.Equal("sip:alice@atlanta.com", bye.To.Uri.ToString());
        Assert.Equal("1928301774", bye.To.Tag);
        Assert.Equal("sip:bob@biloxi.com", bye.From.Uri.ToString());
        Assert.Equal("uas-tag", bye.From.Tag);
        Assert.Equal(DialogMessages.CallId, bye.CallId);
        Assert.Equal(70, bye.MaxForwards);
        Assert.Empty(bye.Via);
        Assert.Empty(bye.Contact);
        Assert.Equal("sip:bob@192.0.2.4", update.Contact[0].Address!.Uri.ToString());
        Assert.Equal("sip:p1.example.com;lr", dialog.NextHop.ToString());
    }

    [Fact]
    public async Task Ack_and_cancel_are_not_created_with_a_new_cseq_and_terminated_dialogs_create_nothing()
    {
        await using var layer = new SipDialogLayer(new FakeTransactionLayer());
        (SipDialog dialog, _) = DialogTestHelpers.CreateUasDialog(layer, new RecordingDialogHandler());

        Assert.Throws<ArgumentException>(() => dialog.CreateRequest(SipMethod.Ack));
        Assert.Throws<ArgumentException>(() => dialog.CreateRequest(SipMethod.Cancel));
        Assert.Throws<ArgumentException>(() => dialog.CreateRequest(default));
        await DialogTestHelpers.OnExecutorAsync(dialog.Executor, () => dialog.Terminate(SipDialogTerminationReason.Ended));
        Assert.Throws<InvalidOperationException>(() => dialog.CreateRequest(SipMethod.Bye));
    }
}
