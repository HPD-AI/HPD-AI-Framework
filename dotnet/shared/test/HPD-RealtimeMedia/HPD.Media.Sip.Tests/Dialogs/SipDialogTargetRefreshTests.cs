#nullable enable

namespace HPD.Media.Sip.Tests.Dialogs;

/// <summary>Target refresh (RFC 3261 sections 12.2.1.2 and 12.2.2, RFC 3311, RFC 6141; design section 7.3).</summary>
public sealed class SipDialogTargetRefreshTests
{
    private static async Task<(SipDialogLayer Layer, RecordingDialogHandler Handler, SipDialog Dialog)> UasAsync(SipRequest? invite = null, SipTransportInfo? source = null, string localContact = "<sip:bob@192.0.2.4>")
    {
        var layer = new SipDialogLayer(new FakeTransactionLayer());
        var handler = new RecordingDialogHandler();
        (SipDialog dialog, _) = DialogTestHelpers.CreateUasDialog(layer, handler, invite ?? DialogMessages.IncomingInvite(cseq: 1), localContact: localContact, source: source);
        await Task.CompletedTask;
        return (layer, handler, dialog);
    }

    private static async Task<SipResponse> Deliver(SipDialogLayer layer, SipRequest request)
    {
        var server = new FakeServerTransaction(request);
        Assert.True(layer.TryHandleRequest(server));
        return await server.WaitFinalAsync();
    }

    [Theory]
    [InlineData("INVITE")]
    [InlineData("UPDATE")]
    public async Task Received_target_refresh_applies_on_2xx(string method)
    {
        (SipDialogLayer layer, _, SipDialog dialog) = await UasAsync();
        await using (layer)
        {
            SipResponse response = await Deliver(layer, DialogMessages.IncomingInDialog(method, 2, contact: "<sip:alice@198.51.100.7:5070>"));

            Assert.Equal(200, response.StatusCode);
            Assert.Equal("sip:alice@198.51.100.7:5070", dialog.RemoteTarget.ToString());
            Assert.Equal("sip:alice@198.51.100.7:5070", dialog.CreateRequest(SipMethod.Bye).RequestUri.ToString());
            Assert.Equal("sip:bob@192.0.2.4", response.Contact[0].Address!.Uri.ToString());
        }
    }

    [Fact]
    public async Task Rejected_target_refresh_keeps_the_old_target()
    {
        // RFC 6141 section 4.6: an error response to a target refresh must not update the target.
        (SipDialogLayer layer, RecordingDialogHandler handler, SipDialog dialog) = await UasAsync();
        await using (layer)
        {
            handler.OnRequest = (d, t, ct) => d.SendResponseAsync(t, t.CreateResponse(488), ct);

            SipResponse response = await Deliver(layer, DialogMessages.IncomingInDialog("INVITE", 2, contact: "<sip:alice@198.51.100.7>"));

            Assert.Equal(488, response.StatusCode);
            Assert.Equal("sip:alice@pc33.atlanta.com", dialog.RemoteTarget.ToString());
            Assert.Equal(2u, dialog.RemoteCSeq);
        }
    }

    [Fact]
    public async Task Reliable_provisional_applies_the_target_refresh()
    {
        // RFC 6141 section 4.6: a reliable provisional accepts the refresh too (pj/sip_dialog.c:1910-1916).
        (SipDialogLayer layer, RecordingDialogHandler handler, SipDialog dialog) = await UasAsync();
        await using (layer)
        {
            handler.OnRequest = async (d, t, ct) =>
            {
                SipResponse unreliable = t.CreateResponse(180);
                await d.SendResponseAsync(t, unreliable, ct);
                Assert.Equal("sip:alice@pc33.atlanta.com", d.RemoteTarget.ToString());
                SipResponse reliable = t.CreateResponse(183);
                reliable.Headers.Add(SipHeaderNames.RSeq, "1");
                reliable.Headers.Add(SipHeaderNames.Require, "100rel");
                await d.SendResponseAsync(t, reliable, ct);
                Assert.Equal("sip:alice@198.51.100.7", d.RemoteTarget.ToString());
                await d.SendResponseAsync(t, t.CreateResponse(200), ct);
            };

            await Deliver(layer, DialogMessages.IncomingInDialog("INVITE", 2, contact: "<sip:alice@198.51.100.7>"));
            Assert.Equal("sip:alice@198.51.100.7", dialog.RemoteTarget.ToString());
        }
    }

    [Fact]
    public async Task Non_refresh_requests_do_not_change_the_target_and_route_set_never_changes()
    {
        // RFC 3261 section 12.2: only target refresh requests change the remote target; no request changes the route set.
        SipRequest invite = DialogMessages.IncomingInvite(cseq: 1, recordRoute: "Record-Route: <sip:p1.example.com;lr>");
        (SipDialogLayer layer, _, SipDialog dialog) = await UasAsync(invite);
        await using (layer)
        {
            await Deliver(layer, DialogMessages.IncomingInDialog("INFO", 2, contact: "<sip:alice@198.51.100.7>"));
            Assert.Equal("sip:alice@pc33.atlanta.com", dialog.RemoteTarget.ToString());

            await Deliver(layer, DialogMessages.IncomingInDialog("INVITE", 3, contact: "<sip:alice@198.51.100.8>", extra: "Record-Route: <sip:other.example.com;lr>"));
            Assert.Equal("sip:alice@198.51.100.8", dialog.RemoteTarget.ToString());
            Assert.Equal(["sip:p1.example.com;lr"], dialog.RouteSet.Select(route => route.Uri.ToString()));
        }
    }

    [Fact]
    public async Task Later_accepted_refresh_supersedes_an_older_pending_one()
    {
        // pj/sip_dialog.c:1923-1934: an accepted request supersedes older pending ones, whatever order they are answered in.
        (SipDialogLayer layer, RecordingDialogHandler handler, SipDialog dialog) = await UasAsync();
        await using (layer)
        {
            var held = new List<(SipDialog Dialog, ISipServerTransaction Transaction)>();
            handler.OnRequest = (d, t, ct) =>
            {
                held.Add((d, t));
                return ValueTask.CompletedTask;
            };
            var older = new FakeServerTransaction(DialogMessages.IncomingInDialog("UPDATE", 2, contact: "<sip:alice@198.51.100.2>"));
            var newer = new FakeServerTransaction(DialogMessages.IncomingInDialog("UPDATE", 3, contact: "<sip:alice@198.51.100.3>"));
            Assert.True(layer.TryHandleRequest(older));
            Assert.True(layer.TryHandleRequest(newer));
            await DialogTestHelpers.FlushAsync(dialog.Executor);

            await dialog.SendResponseAsync(newer, newer.CreateResponse(200), CancellationToken.None);
            await dialog.SendResponseAsync(older, older.CreateResponse(200), CancellationToken.None);

            Assert.Equal("sip:alice@198.51.100.3", dialog.RemoteTarget.ToString());
        }
    }

    [Fact]
    public async Task Secure_dialog_refuses_a_sip_contact_with_400_without_advancing_the_cseq()
    {
        // Design section 7.3; pj/sip_dialog.c:2015-2050 (checked before the remote CSeq is updated).
        SipRequest invite = DialogMessages.IncomingInvite(requestUri: "sips:bob@biloxi.com", contact: "<sips:alice@pc33.atlanta.com>", cseq: 1, transport: DialogMessages.Tls);
        (SipDialogLayer layer, RecordingDialogHandler handler, SipDialog dialog) = await UasAsync(invite, DialogMessages.Tls, "<sips:bob@192.0.2.4>");
        await using (layer)
        {
            Assert.True(dialog.Secure);

            SipResponse refused = await Deliver(layer, DialogMessages.IncomingInDialog("INVITE", 2, contact: "<sip:alice@198.51.100.7>"));
            SipResponse accepted = await Deliver(layer, DialogMessages.IncomingInDialog("INVITE", 2, contact: "<sips:alice@198.51.100.7>"));

            Assert.Equal(400, refused.StatusCode);
            Assert.Equal(200, accepted.StatusCode);
            Assert.Equal("sips:alice@198.51.100.7", dialog.RemoteTarget.ToString());
            Assert.Single(handler.Requests);
        }
    }

    [Theory]
    [InlineData("<tel:+15551234567>")]
    [InlineData("*")]
    public async Task Target_refresh_with_an_unusable_contact_gets_400(string contact)
    {
        (SipDialogLayer layer, _, SipDialog dialog) = await UasAsync();
        await using (layer)
        {
            SipResponse response = await Deliver(layer, DialogMessages.IncomingInDialog("UPDATE", 2, contact: contact));

            Assert.Equal(400, response.StatusCode);
            Assert.Equal(1u, dialog.RemoteCSeq);
        }
    }

    [Fact]
    public async Task Uac_applies_the_contact_of_a_2xx_to_its_update()
    {
        // RFC 3261 section 12.2.1.2 / RFC 3311: a 2xx to a target refresh replaces the remote target (pj/sip_dialog.c:2445-2475).
        var transactions = new FakeTransactionLayer();
        await using var layer = new SipDialogLayer(transactions);
        SipRequest invite = DialogMessages.OutgoingInvite();
        SipDialogSet set = layer.CreateUacDialogSet(invite, new RecordingDialogHandler());
        SipDialog dialog = (await DialogTestHelpers.OnExecutorAsync(set.Executor, () => set.ProcessResponse(DialogMessages.IncomingResponse(invite, 200, "b", "<sip:bob@192.0.2.4>")))).Dialog!;
        transactions.AutoRespond = transaction => SipResponse.Create(transaction.Request, 200) is var ok && transaction.Request.Method == SipMethod.Update
            ? WithContact(ok, "<sip:bob@203.0.113.9>")
            : ok;

        await dialog.SendRequestAsync(dialog.CreateRequest(SipMethod.Update));
        Assert.Equal("sip:bob@203.0.113.9", dialog.RemoteTarget.ToString());

        // INFO is not a target refresh: its 2xx Contact is ignored.
        transactions.AutoRespond = transaction => WithContact(SipResponse.Create(transaction.Request, 200), "<sip:bob@203.0.113.10>");
        await dialog.SendRequestAsync(dialog.CreateRequest(SipMethod.Info));
        Assert.Equal("sip:bob@203.0.113.9", dialog.RemoteTarget.ToString());
    }

    [Fact]
    public async Task Uac_applies_the_contact_of_a_2xx_to_a_reinvite_through_ApplyResponse()
    {
        await using var layer = new SipDialogLayer(new FakeTransactionLayer());
        SipRequest invite = DialogMessages.OutgoingInvite();
        SipDialogSet set = layer.CreateUacDialogSet(invite, new RecordingDialogHandler());
        SipDialog dialog = (await DialogTestHelpers.OnExecutorAsync(set.Executor, () => set.ProcessResponse(DialogMessages.IncomingResponse(invite, 200, "b", "<sip:bob@192.0.2.4>")))).Dialog!;
        SipRequest reinvite = dialog.CreateRequest(SipMethod.Invite);
        SipResponse ok = WithContact(SipResponse.Create(reinvite, 200), "<sip:bob@203.0.113.9>");

        SipDialogResponseEffect effect = await DialogTestHelpers.OnExecutorAsync(set.Executor, () => dialog.ApplyResponse(reinvite, ok, SipClientTransactionFailure.None));

        Assert.Equal(SipDialogResponseEffect.None, effect);
        Assert.Equal("sip:bob@203.0.113.9", dialog.RemoteTarget.ToString());
        Assert.Equal("sip:alice@pc33.atlanta.com", reinvite.Contact[0].Address!.Uri.ToString());
    }

    [Fact]
    public async Task Secure_uac_dialog_ignores_a_sip_contact_in_a_response()
    {
        // A response cannot be refused; the downgrade is ignored (pj/sip_dialog.c:1851-1860).
        await using var layer = new SipDialogLayer(new FakeTransactionLayer());
        SipRequest invite = DialogMessages.OutgoingInvite("sips:bob@biloxi.com", contact: "sips:alice@pc33.atlanta.com");
        SipDialogSet set = layer.CreateUacDialogSet(invite, new RecordingDialogHandler());
        SipDialog dialog = (await DialogTestHelpers.OnExecutorAsync(set.Executor, () =>
            set.ProcessResponse(DialogMessages.IncomingResponse(invite, 200, "b", "<sips:bob@192.0.2.4>", transport: DialogMessages.Tls)))).Dialog!;
        SipRequest reinvite = dialog.CreateRequest(SipMethod.Invite);

        await DialogTestHelpers.OnExecutorAsync(set.Executor, () => dialog.ApplyResponse(reinvite, WithContact(SipResponse.Create(reinvite, 200), "<sip:bob@203.0.113.9>"), SipClientTransactionFailure.None));

        Assert.True(dialog.Secure);
        Assert.Equal("sips:bob@192.0.2.4", dialog.RemoteTarget.ToString());
    }

    private static SipResponse WithContact(SipResponse response, string contact)
    {
        response.Headers.Set(SipHeaderNames.Contact, contact);
        if (response.To.Tag is null)
        {
            response.Headers.Set(SipHeaderNames.To, response.To.WithTag("b").ToString());
        }

        return response;
    }
}
