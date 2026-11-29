#nullable enable

using System.Collections.Concurrent;

namespace HPD.Media.Sip.Tests.Dialogs;

/// <summary>CSeq rules of dialogs (RFC 3261 sections 8.1.1.5, 12.2.1.1, 12.2.2; design section 7.2).</summary>
public sealed class SipDialogCSeqTests
{
    private static async Task<SipResponse> Deliver(SipDialogLayer layer, SipRequest request)
    {
        var server = new FakeServerTransaction(request);
        Assert.True(layer.TryHandleRequest(server));
        return await server.WaitFinalAsync();
    }

    [Fact]
    public async Task Lower_or_equal_remote_cseq_gets_500_and_changes_nothing()
    {
        // RFC 3261 section 12.2.2 (lower: 500) and design section 7.2 / pj/sip_dialog.c:1992-2009 (equal: 500 too).
        await using var layer = new SipDialogLayer(new FakeTransactionLayer());
        var handler = new RecordingDialogHandler();
        (SipDialog dialog, _) = DialogTestHelpers.CreateUasDialog(layer, handler, DialogMessages.IncomingInvite(cseq: 100));

        SipResponse lower = await Deliver(layer, DialogMessages.IncomingInDialog("INFO", 99));
        SipResponse equal = await Deliver(layer, DialogMessages.IncomingInDialog("INFO", 100));

        Assert.Equal(500, lower.StatusCode);
        Assert.Equal(500, equal.StatusCode);
        Assert.Equal(100u, dialog.RemoteCSeq);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Higher_remote_cseq_with_a_gap_is_accepted_and_becomes_the_remote_cseq()
    {
        // RFC 3261 section 12.2.2: a jump of more than one (a challenged request the UAS never saw) is not an error.
        await using var layer = new SipDialogLayer(new FakeTransactionLayer());
        var handler = new RecordingDialogHandler();
        (SipDialog dialog, _) = DialogTestHelpers.CreateUasDialog(layer, handler, DialogMessages.IncomingInvite(cseq: 100));

        Assert.Equal(200, (await Deliver(layer, DialogMessages.IncomingInDialog("INFO", 105))).StatusCode);
        Assert.Equal(105u, dialog.RemoteCSeq);
        Assert.Equal(500, (await Deliver(layer, DialogMessages.IncomingInDialog("BYE", 104))).StatusCode);
        Assert.Equal(200, (await Deliver(layer, DialogMessages.IncomingInDialog("BYE", 106))).StatusCode);
        Assert.Equal(106u, dialog.RemoteCSeq);
        Assert.Equal(["request INFO 105", "request BYE 106"], handler.Events);
    }

    [Fact]
    public async Task Uac_dialog_takes_its_remote_cseq_from_the_first_request_received()
    {
        // RFC 3261 section 12.1.2: the UAC remote sequence number starts empty; section 12.2.2: the first request sets it.
        await using var layer = new SipDialogLayer(new FakeTransactionLayer());
        var handler = new RecordingDialogHandler();
        SipRequest invite = DialogMessages.OutgoingInvite();
        SipDialogSet set = layer.CreateUacDialogSet(invite, handler);
        SipDialog dialog = (await DialogTestHelpers.OnExecutorAsync(set.Executor, () => set.ProcessResponse(DialogMessages.IncomingResponse(invite, 200, "bob", "<sip:bob@192.0.2.4>")))).Dialog!;
        Assert.Null(dialog.RemoteCSeq);

        // The peer's first request may carry any CSeq, even 1, lower than ours.
        SipResponse response = await Deliver(layer, DialogMessages.IncomingInDialog("INFO", 1, localTag: "uac-tag", remoteTag: "bob"));

        Assert.Equal(200, response.StatusCode);
        Assert.Equal(1u, dialog.RemoteCSeq);
    }

    [Fact]
    public async Task Ack_is_not_checked_against_the_remote_cseq()
    {
        // ACK and CANCEL carry the CSeq of the request they acknowledge or cancel (RFC 3261 section 12.2.1.1).
        await using var layer = new SipDialogLayer(new FakeTransactionLayer());
        var handler = new RecordingDialogHandler();
        (SipDialog dialog, _) = DialogTestHelpers.CreateUasDialog(layer, handler, DialogMessages.IncomingInvite(cseq: 100));
        Assert.Equal(200, (await Deliver(layer, DialogMessages.IncomingInDialog("UPDATE", 101))).StatusCode);

        Assert.True(layer.OnAck(DialogMessages.IncomingInDialog("ACK", 100), null));
        await DialogTestHelpers.FlushAsync(dialog.Executor);

        Assert.Single(handler.Acks);
        Assert.Equal(101u, dialog.RemoteCSeq);
    }

    [Fact]
    public async Task Local_cseq_increments_atomically_under_concurrent_creation()
    {
        // Design section 7.2: SIPSorcery's unsynchronized CSeq++ (ss/core/SIP/SIPDialogue.cs:384-401) is the bug to avoid.
        await using var layer = new SipDialogLayer(new FakeTransactionLayer());
        SipRequest invite = DialogMessages.OutgoingInvite(cseq: 1000);
        SipDialogSet set = layer.CreateUacDialogSet(invite, new RecordingDialogHandler());
        SipDialog dialog = (await DialogTestHelpers.OnExecutorAsync(set.Executor, () => set.ProcessResponse(DialogMessages.IncomingResponse(invite, 200, "b", "<sip:b@192.0.2.4>")))).Dialog!;
        var numbers = new ConcurrentBag<uint>();

        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() =>
        {
            for (int i = 0; i < 1000; i++)
            {
                numbers.Add(dialog.CreateRequest(SipMethod.Info).CSeq.Number);
            }
        })));

        Assert.Equal(Enumerable.Range(1001, 8000).Select(value => (uint)value), numbers.Order());
        Assert.Equal(9000u, dialog.LocalCSeq);
    }

    [Fact]
    public async Task Ack_reuses_the_invite_cseq_and_copies_its_credentials()
    {
        // RFC 3261 sections 13.2.2.4 and 22.1; re/sip/dialog.c:557-574.
        await using var layer = new SipDialogLayer(new FakeTransactionLayer());
        SipRequest invite = DialogMessages.OutgoingInvite(cseq: 7);
        invite.Headers.Add(SipHeaderNames.ProxyAuthorization, "Digest username=\"alice\", realm=\"atlanta.com\", nonce=\"n\", uri=\"sip:bob@biloxi.com\", response=\"00\"");
        SipDialogSet set = layer.CreateUacDialogSet(invite, new RecordingDialogHandler());
        SipDialog dialog = (await DialogTestHelpers.OnExecutorAsync(set.Executor, () => set.ProcessResponse(DialogMessages.IncomingResponse(invite, 200, "b", "<sip:b@192.0.2.4>", "Record-Route: <sip:p1.example.com;lr>")))).Dialog!;

        SipRequest ack = dialog.CreateAck(7, invite);

        Assert.Equal(new SipCSeq(7, SipMethod.Ack), ack.CSeq);
        Assert.Equal(7u, dialog.LocalCSeq);
        Assert.Equal("sip:b@192.0.2.4", ack.RequestUri.ToString());
        Assert.Equal(["sip:p1.example.com;lr"], ack.Route.Select(route => route.Uri.ToString()));
        Assert.Single(ack.Headers.GetAll(SipHeaderNames.ProxyAuthorization));
        Assert.Empty(ack.Contact);

        // An ACK can still be created after the dialog ended (a retransmitted 2xx is acknowledged).
        await DialogTestHelpers.OnExecutorAsync(set.Executor, () => dialog.Terminate(SipDialogTerminationReason.Ended));
        Assert.Equal(7u, dialog.CreateAck(7).CSeq.Number);
    }

    [Fact]
    public async Task Local_cseq_space_exhaustion_is_reported()
    {
        await using var layer = new SipDialogLayer(new FakeTransactionLayer());
        SipRequest invite = DialogMessages.OutgoingInvite(cseq: uint.MaxValue);
        SipDialogSet set = layer.CreateUacDialogSet(invite, new RecordingDialogHandler());
        SipDialog dialog = (await DialogTestHelpers.OnExecutorAsync(set.Executor, () => set.ProcessResponse(DialogMessages.IncomingResponse(invite, 200, "b", "<sip:b@192.0.2.4>")))).Dialog!;

        Assert.Throws<InvalidOperationException>(() => dialog.CreateRequest(SipMethod.Bye));
    }
}
