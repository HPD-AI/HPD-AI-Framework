#nullable enable

using HPD.Media.Sip.Tests.Transport;

namespace HPD.Media.Sip.Tests.Dialogs;

/// <summary>
/// The dialog layer: matching, 481, back-pressure, termination (RFC 5057, design section 7.4), BYE races, Replaces lookup,
/// in-dialog authentication, and dialog-set lifetime.
/// </summary>
public sealed class SipDialogLayerTests
{
    [Fact]
    public async Task Request_for_an_unknown_dialog_gets_481()
    {
        // RFC 3261 section 12.2.2; pj/sip_ua_layer.c:664-680 (unknown dialog set) and 714-719 (known set, unknown remote tag).
        await using var layer = new SipDialogLayer(new FakeTransactionLayer());
        var handler = new RecordingDialogHandler();
        DialogTestHelpers.CreateUasDialog(layer, handler);
        var unknownSet = new FakeServerTransaction(DialogMessages.IncomingInDialog("BYE", 2, localTag: "nobody"));
        var unknownRemote = new FakeServerTransaction(DialogMessages.IncomingInDialog("BYE", 2, remoteTag: "someone-else"));
        var otherCall = new FakeServerTransaction(DialogMessages.IncomingInDialog("BYE", 2, callId: "other@host"));

        Assert.True(layer.TryHandleRequest(unknownSet));
        Assert.True(layer.TryHandleRequest(unknownRemote));
        Assert.True(layer.TryHandleRequest(otherCall));

        Assert.Equal(481, (await unknownSet.WaitFinalAsync()).StatusCode);
        Assert.Equal(481, (await unknownRemote.WaitFinalAsync()).StatusCode);
        Assert.Equal(481, (await otherCall.WaitFinalAsync()).StatusCode);
        Assert.Empty(handler.Requests);
    }

    [Fact]
    public async Task Requests_the_layer_does_not_own_are_left_to_the_user_agent()
    {
        await using var layer = new SipDialogLayer(new FakeTransactionLayer());
        var noToTag = new FakeServerTransaction(DialogMessages.IncomingInvite());
        var cancel = new FakeServerTransaction(DialogMessages.IncomingInDialog("CANCEL", 1));
        var register = new FakeServerTransaction(DialogMessages.IncomingInDialog("REGISTER", 1));
        var ack = new FakeServerTransaction(DialogMessages.IncomingInDialog("ACK", 1));

        Assert.False(layer.TryHandleRequest(noToTag));
        Assert.False(layer.TryHandleRequest(cancel));
        Assert.False(layer.TryHandleRequest(register));
        Assert.False(layer.TryHandleRequest(ack));
        Assert.All(new[] { noToTag, cancel, register, ack }, server => Assert.Empty(server.Responses));
    }

    [Fact]
    public async Task Ack_for_an_unknown_dialog_is_refused_and_never_answered()
    {
        // pj/sip_ua_layer.c:672-680: no 481 for ACK.
        await using var layer = new SipDialogLayer(new FakeTransactionLayer());

        Assert.False(layer.OnAck(DialogMessages.IncomingInDialog("ACK", 1), null));
        Assert.False(layer.OnAck(DialogMessages.IncomingInvite(), null));
    }

    [Fact]
    public async Task Full_dialog_queue_answers_new_requests_500_with_retry_after_but_takes_acks()
    {
        // Design section 11.2.
        await using var layer = new SipDialogLayer(new FakeTransactionLayer(), new SipDialogLayerOptions { QueueCapacity = 2 });
        var handler = new RecordingDialogHandler();
        var gate = new TaskCompletionSource();
        handler.OnRequest = async (d, t, ct) =>
        {
            await gate.Task;
            await d.SendResponseAsync(t, t.CreateResponse(200), ct);
        };
        (SipDialog dialog, _) = DialogTestHelpers.CreateUasDialog(layer, handler, DialogMessages.IncomingInvite(cseq: 1));

        var first = new FakeServerTransaction(DialogMessages.IncomingInDialog("INFO", 2));
        Assert.True(layer.TryHandleRequest(first));
        await DialogTestHelpers.WaitUntilAsync(() => !handler.Requests.IsEmpty);
        var queued = new[] { new FakeServerTransaction(DialogMessages.IncomingInDialog("INFO", 3)), new FakeServerTransaction(DialogMessages.IncomingInDialog("INFO", 4)) };
        foreach (FakeServerTransaction server in queued)
        {
            Assert.True(layer.TryHandleRequest(server));
        }

        var refused = new FakeServerTransaction(DialogMessages.IncomingInDialog("INFO", 5));
        Assert.True(layer.TryHandleRequest(refused));
        SipResponse busy = await refused.WaitFinalAsync();
        Assert.Equal(500, busy.StatusCode);
        Assert.Equal("1", busy.Headers.Get(SipHeaderNames.RetryAfter));
        Assert.True(layer.OnAck(DialogMessages.IncomingInDialog("ACK", 1), null));

        gate.SetResult();
        await DialogTestHelpers.FlushAsync(dialog.Executor);
        Assert.All(queued, server => Assert.Equal(200, server.LastResponse!.StatusCode));
        Assert.Single(handler.Acks);
        Assert.False(handler.Overlapped);
    }

    [Fact]
    public async Task Late_requests_to_a_terminated_dialog_get_200_for_bye_and_481_otherwise()
    {
        // Design section 8.5 and pjua/sip_inv.c:6940-6980: a crossing BYE gets 200; anything else 481.
        await using var layer = new SipDialogLayer(new FakeTransactionLayer());
        var handler = new RecordingDialogHandler();
        (SipDialog dialog, _) = DialogTestHelpers.CreateUasDialog(layer, handler, DialogMessages.IncomingInvite(cseq: 1));
        await DialogTestHelpers.OnExecutorAsync(dialog.Executor, () => dialog.Terminate(SipDialogTerminationReason.Ended));

        var bye = new FakeServerTransaction(DialogMessages.IncomingInDialog("BYE", 2));
        var reinvite = new FakeServerTransaction(DialogMessages.IncomingInDialog("INVITE", 3, contact: "<sip:alice@pc33.atlanta.com>"));
        Assert.True(layer.TryHandleRequest(bye));
        Assert.True(layer.TryHandleRequest(reinvite));

        Assert.Equal(200, (await bye.WaitFinalAsync()).StatusCode);
        Assert.Equal(481, (await reinvite.WaitFinalAsync()).StatusCode);
        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData(481)]
    [InlineData(404)]
    [InlineData(410)]
    [InlineData(416)]
    [InlineData(482)]
    [InlineData(483)]
    [InlineData(484)]
    [InlineData(485)]
    [InlineData(502)]
    [InlineData(604)]
    public async Task Dialog_ending_responses_terminate_the_dialog(int status)
    {
        // Design section 7.4 (RFC 5057 section 5.1).
        var transactions = new FakeTransactionLayer { AutoRespond = transaction => SipResponse.Create(transaction.Request, status) };
        await using var layer = new SipDialogLayer(transactions);
        var handler = new RecordingDialogHandler();
        (SipDialog dialog, _) = DialogTestHelpers.CreateUasDialog(layer, handler);

        SipResponse response = await dialog.SendRequestAsync(dialog.CreateRequest(SipMethod.Info));
        await DialogTestHelpers.FlushAsync(dialog.Executor);

        Assert.Equal(status, response.StatusCode);
        Assert.Equal(SipDialogState.Terminated, dialog.State);
        Assert.Equal(SipDialogTerminationReason.ErrorResponse, dialog.TerminationReason);
        Assert.Single(handler.Terminations);
        Assert.Empty(handler.UsageFailures);
    }

    [Theory]
    [InlineData(SipClientTransactionFailure.Timeout)]
    [InlineData(SipClientTransactionFailure.TransportError)]
    [InlineData(SipClientTransactionFailure.ResolutionFailed)]
    public async Task Timeout_or_transport_failure_ends_only_the_usage(SipClientTransactionFailure failure)
    {
        // Design section 7.4: 408 or a synthesized 503 ends the usage of the request; the owner sends BYE for an INVITE usage.
        var transactions = new FakeTransactionLayer();
        await using var layer = new SipDialogLayer(transactions);
        var handler = new RecordingDialogHandler();
        (SipDialog dialog, _) = DialogTestHelpers.CreateUasDialog(layer, handler);

        ValueTask<SipResponse> sending = dialog.SendRequestAsync(dialog.CreateRequest(SipMethod.Info));
        (await transactions.NextSentAsync()).Fail(failure);
        SipResponse response = await sending;
        await DialogTestHelpers.FlushAsync(dialog.Executor);

        Assert.Equal(failure == SipClientTransactionFailure.Timeout ? 408 : 503, response.StatusCode);
        Assert.Equal(SipDialogState.Confirmed, dialog.State);
        (SipDialog Dialog, SipRequest Request, SipResponse Response) usage = Assert.Single(handler.UsageFailures);
        Assert.Same(dialog, usage.Dialog);
        Assert.Equal(SipMethod.Info, usage.Request.Method);
    }

    [Fact]
    public async Task Peer_503_and_other_failures_change_nothing()
    {
        var transactions = new FakeTransactionLayer { AutoRespond = transaction => SipResponse.Create(transaction.Request, 503) };
        await using var layer = new SipDialogLayer(transactions);
        var handler = new RecordingDialogHandler();
        (SipDialog dialog, _) = DialogTestHelpers.CreateUasDialog(layer, handler);

        await dialog.SendRequestAsync(dialog.CreateRequest(SipMethod.Info));
        transactions.AutoRespond = transaction => SipResponse.Create(transaction.Request, 488);
        await dialog.SendRequestAsync(dialog.CreateRequest(SipMethod.Update));
        await DialogTestHelpers.FlushAsync(dialog.Executor);

        Assert.Equal(SipDialogState.Confirmed, dialog.State);
        Assert.Empty(handler.UsageFailures);
        Assert.Empty(handler.Terminations);
    }

    [Fact]
    public async Task Crossing_byes_terminate_the_dialog_once()
    {
        // Both sides send BYE at once: ours meets the peer's. The peer's BYE is answered and ends the dialog; our BYE's 481
        // then finds it already ended (no second termination).
        var transactions = new FakeTransactionLayer();
        await using var layer = new SipDialogLayer(transactions);
        var handler = new RecordingDialogHandler();
        handler.OnRequest = async (d, t, ct) =>
        {
            await d.SendResponseAsync(t, t.CreateResponse(200), ct);
            if (t.Request.Method == SipMethod.Bye)
            {
                d.Terminate(SipDialogTerminationReason.Ended);
            }
        };
        (SipDialog dialog, _) = DialogTestHelpers.CreateUasDialog(layer, handler, DialogMessages.IncomingInvite(cseq: 1));

        ValueTask<SipResponse> ourBye = dialog.SendRequestAsync(dialog.CreateRequest(SipMethod.Bye));
        FakeClientTransaction sent = await transactions.NextSentAsync();
        var theirBye = new FakeServerTransaction(DialogMessages.IncomingInDialog("BYE", 2));
        Assert.True(layer.TryHandleRequest(theirBye));
        Assert.Equal(200, (await theirBye.WaitFinalAsync()).StatusCode);
        sent.Respond(481);
        Assert.Equal(481, (await ourBye).StatusCode);
        await DialogTestHelpers.FlushAsync(dialog.Executor);

        (SipDialog Dialog, SipDialogTerminationReason Reason) termination = Assert.Single(handler.Terminations);
        Assert.Equal(SipDialogTerminationReason.Ended, termination.Reason);
        Assert.Equal(SipDialogState.Terminated, dialog.State);
    }

    [Fact]
    public async Task Handler_that_throws_before_answering_gets_a_500_sent_and_the_failure_reported()
    {
        var reported = new List<Exception>();
        await using var layer = new SipDialogLayer(new FakeTransactionLayer(), new SipDialogLayerOptions { UnhandledException = reported.Add });
        var handler = new RecordingDialogHandler { OnRequest = (_, _, _) => throw new InvalidOperationException("handler bug") };
        (SipDialog dialog, _) = DialogTestHelpers.CreateUasDialog(layer, handler);

        var info = new FakeServerTransaction(DialogMessages.IncomingInDialog("INFO", 314160));
        Assert.True(layer.TryHandleRequest(info));

        Assert.Equal(500, (await info.WaitFinalAsync()).StatusCode);
        await DialogTestHelpers.FlushAsync(dialog.Executor);
        Assert.Equal("handler bug", Assert.Single(reported).Message);
    }

    [Fact]
    public async Task Server_transaction_failures_reach_the_dialog_and_drop_a_pending_refresh()
    {
        await using var layer = new SipDialogLayer(new FakeTransactionLayer());
        var handler = new RecordingDialogHandler();
        var held = new List<ISipServerTransaction>();
        handler.OnRequest = (_, t, _) =>
        {
            held.Add(t);
            return ValueTask.CompletedTask;
        };
        (SipDialog dialog, FakeServerTransaction invite) = DialogTestHelpers.CreateUasDialog(layer, handler, DialogMessages.IncomingInvite(cseq: 1), status: 180);
        await dialog.SendResponseAsync(invite, invite.CreateResponse(180), CancellationToken.None);

        var update = new FakeServerTransaction(DialogMessages.IncomingInDialog("UPDATE", 2, contact: "<sip:alice@198.51.100.2>"));
        Assert.True(layer.TryHandleRequest(update));
        await DialogTestHelpers.FlushAsync(dialog.Executor);
        Assert.True(layer.TryHandleServerTransactionFailed(update, SipServerTransactionFailure.TransportError));
        Assert.True(layer.TryHandleServerTransactionFailed(invite, SipServerTransactionFailure.AckTimeout));
        await DialogTestHelpers.FlushAsync(dialog.Executor);
        await dialog.SendResponseAsync(update, update.CreateResponse(200), CancellationToken.None);

        Assert.Equal([SipServerTransactionFailure.TransportError, SipServerTransactionFailure.AckTimeout], handler.Failures.Select(entry => entry.Failure));
        Assert.Equal("sip:alice@pc33.atlanta.com", dialog.RemoteTarget.ToString());
        Assert.False(layer.TryHandleServerTransactionFailed(new FakeServerTransaction(DialogMessages.IncomingInvite(fromTag: "x")), SipServerTransactionFailure.AckTimeout));
    }

    [Fact]
    public async Task Replaces_lookup_follows_pjsip()
    {
        // pjua/sip_replaces.c:249-318; RFC 3891 section 3. The to-tag is the local tag, the from-tag the remote tag.
        await using var layer = new SipDialogLayer(new FakeTransactionLayer());
        var handler = new RecordingDialogHandler();
        (SipDialog confirmed, _) = DialogTestHelpers.CreateUasDialog(layer, handler);
        (SipDialog earlyUas, _) = DialogTestHelpers.CreateUasDialog(layer, handler, DialogMessages.IncomingInvite(fromTag: "caller-2"), status: 180, toTag: "early-local");
        SipRequest invite = DialogMessages.OutgoingInvite(localTag: "uac-local");
        SipDialogSet uacSet = layer.CreateUacDialogSet(invite, handler);
        SipDialog earlyUac = (await DialogTestHelpers.OnExecutorAsync(uacSet.Executor, () => uacSet.ProcessResponse(DialogMessages.IncomingResponse(invite, 180, "callee", "<sip:c@192.0.2.1>")))).Dialog!;

        Assert.True(layer.TryFindForReplaces(new SipReplaces(DialogMessages.CallId, "uas-tag", "1928301774"), out SipDialog? found, out _));
        Assert.Same(confirmed, found);
        Assert.True(layer.TryFindForReplaces(new SipReplaces(DialogMessages.CallId, "uac-local", "callee", EarlyOnly: true), out found, out _));
        Assert.Same(earlyUac, found);

        Assert.False(layer.TryFindForReplaces(new SipReplaces(DialogMessages.CallId, "nope", "1928301774"), out _, out int status));
        Assert.Equal(481, status);
        Assert.False(layer.TryFindForReplaces(new SipReplaces(DialogMessages.CallId, "uas-tag", "1928301774", EarlyOnly: true), out _, out status));
        Assert.Equal(486, status);
        Assert.False(layer.TryFindForReplaces(new SipReplaces(DialogMessages.CallId, "early-local", "caller-2"), out _, out status));
        Assert.Equal(481, status);
        await DialogTestHelpers.OnExecutorAsync(confirmed.Executor, () => confirmed.Terminate(SipDialogTerminationReason.Ended));
        Assert.False(layer.TryFindForReplaces(new SipReplaces(DialogMessages.CallId, "uas-tag", "1928301774"), out _, out status));
        Assert.Equal(603, status);
        Assert.NotNull(earlyUas);
    }

    [Fact]
    public async Task Challenged_request_is_retried_with_credentials_and_the_next_cseq()
    {
        // RFC 3261 section 22.2 (same Call-ID and tags, CSeq + 1, new transaction); FreeSWITCH challenges BYE
        // (re/sipsess/close.c:21-56).
        var transactions = new FakeTransactionLayer();
        await using var layer = new SipDialogLayer(transactions);
        var options = new SipDialogOptions { Credentials = [new SipCredentials { UserName = "bob", Password = "zanzibar" }] };
        (SipDialog dialog, _) = DialogTestHelpers.CreateUasDialog(layer, new RecordingDialogHandler(), options: options);

        SipRequest bye = dialog.CreateRequest(SipMethod.Bye);
        ValueTask<SipResponse> sending = dialog.SendRequestAsync(bye);
        FakeClientTransaction first = await transactions.NextSentAsync();
        first.Respond(407, response => response.Headers.Add(SipHeaderNames.ProxyAuthenticate, "Digest realm=\"atlanta.com\", nonce=\"f84f1cec41e6cbe5aea9c8e88d359\", qop=\"auth\", algorithm=MD5"));
        FakeClientTransaction second = await transactions.NextSentAsync();
        second.Respond(200);
        SipResponse final = await sending;

        Assert.Equal(200, final.StatusCode);
        Assert.False(first.Request.Headers.Contains(SipHeaderNames.ProxyAuthorization));
        Assert.Contains("username=\"bob\"", second.Request.Headers.Get(SipHeaderNames.ProxyAuthorization));
        Assert.Equal(bye.CSeq.Number + 1, second.Request.CSeq.Number);
        Assert.Equal(SipMethod.Bye, second.Request.CSeq.Method);
        Assert.Equal(bye.CallId, second.Request.CallId);
        Assert.Equal(bye.From.Tag, second.Request.From.Tag);
        Assert.Equal(bye.To.Tag, second.Request.To.Tag);
        Assert.Equal(second.Request.CSeq.Number, dialog.LocalCSeq);
    }

    [Fact]
    public async Task Challenge_without_credentials_is_the_final_response_and_rejected_credentials_throw()
    {
        var transactions = new FakeTransactionLayer();
        await using var layer = new SipDialogLayer(transactions);
        (SipDialog plain, _) = DialogTestHelpers.CreateUasDialog(layer, new RecordingDialogHandler());
        const string challenge = "Digest realm=\"atlanta.com\", nonce=\"abc\", algorithm=MD5";
        transactions.AutoRespond = transaction => Challenge(transaction.Request, challenge);

        Assert.Equal(401, (await plain.SendRequestAsync(plain.CreateRequest(SipMethod.Info))).StatusCode);

        var options = new SipDialogOptions { Credentials = [new SipCredentials { UserName = "bob", Password = "wrong" }] };
        (SipDialog withCredentials, _) = DialogTestHelpers.CreateUasDialog(layer, new RecordingDialogHandler(), DialogMessages.IncomingInvite(fromTag: "c2"), options: options, toTag: "local-2");
        SipAuthenticationFailedException failure = await Assert.ThrowsAsync<SipAuthenticationFailedException>(async () => await withCredentials.SendRequestAsync(withCredentials.CreateRequest(SipMethod.Bye)));
        Assert.Equal(SipAuthenticationFailureReason.CredentialsRejected, failure.Reason);
    }

    [Fact]
    public async Task Pre_emptive_credentials_are_sent_when_enabled()
    {
        // Design section 9.2: PreemptiveInDialog sends the last answered challenge with the next nonce count.
        var transactions = new FakeTransactionLayer();
        await using var layer = new SipDialogLayer(transactions);
        var options = new SipDialogOptions { Credentials = [new SipCredentials { UserName = "bob", Password = "zanzibar" }], PreemptiveCredentials = true };
        (SipDialog dialog, _) = DialogTestHelpers.CreateUasDialog(layer, new RecordingDialogHandler(), options: options);
        const string challenge = "Digest realm=\"atlanta.com\", nonce=\"abc\", qop=\"auth\", algorithm=MD5";
        int count = 0;
        transactions.AutoRespond = transaction => Interlocked.Increment(ref count) == 1 ? Challenge(transaction.Request, challenge) : SipResponse.Create(transaction.Request, 200);

        await dialog.SendRequestAsync(dialog.CreateRequest(SipMethod.Info));
        await dialog.SendRequestAsync(dialog.CreateRequest(SipMethod.Info));

        IReadOnlyList<FakeClientTransaction> sent = transactions.Sent;
        Assert.Equal(3, sent.Count);
        Assert.Contains("nc=00000001", sent[1].Request.Headers.Get(SipHeaderNames.Authorization));
        Assert.Contains("nc=00000002", sent[2].Request.Headers.Get(SipHeaderNames.Authorization));
    }

    [Fact]
    public async Task Abandoned_wait_still_applies_the_response()
    {
        // Design section 11.2: a cancelled SendRequestAsync abandons the wait, not the protocol.
        var transactions = new FakeTransactionLayer();
        await using var layer = new SipDialogLayer(transactions);
        var handler = new RecordingDialogHandler();
        (SipDialog dialog, _) = DialogTestHelpers.CreateUasDialog(layer, handler);
        using var cancel = new CancellationTokenSource();

        ValueTask<SipResponse> sending = dialog.SendRequestAsync(dialog.CreateRequest(SipMethod.Info), cancel.Token);
        FakeClientTransaction sent = await transactions.NextSentAsync();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await sending);
        sent.Respond(481);

        await DialogTestHelpers.WaitUntilAsync(() => dialog.State == SipDialogState.Terminated);
        Assert.Equal(SipDialogTerminationReason.ErrorResponse, dialog.TerminationReason);
    }

    [Fact]
    public async Task Send_request_validates_its_input()
    {
        await using var layer = new SipDialogLayer(new FakeTransactionLayer());
        (SipDialog dialog, _) = DialogTestHelpers.CreateUasDialog(layer, new RecordingDialogHandler());
        SipRequest foreign = DialogMessages.OutgoingInvite();
        foreign.Headers.Set(SipHeaderNames.CallId, "other@host");

        await Assert.ThrowsAsync<ArgumentException>(async () => await dialog.SendRequestAsync(dialog.CreateRequest(SipMethod.Invite)));
        await Assert.ThrowsAsync<ArgumentException>(async () => await dialog.SendRequestAsync(dialog.CreateAck(1)));
        SipRequest info = dialog.CreateRequest(SipMethod.Info);
        info.Headers.Set(SipHeaderNames.CallId, "other@host");
        await Assert.ThrowsAsync<ArgumentException>(async () => await dialog.SendRequestAsync(info));
    }

    [Fact]
    public async Task Requests_use_the_dialog_send_options()
    {
        var transactions = new FakeTransactionLayer { AutoRespond = transaction => SipResponse.Create(transaction.Request, 200) };
        await using var layer = new SipDialogLayer(transactions);
        var options = new SipDialogOptions { ConnectionId = "flow-7", Transport = SipTransportProtocol.Tcp };
        (SipDialog dialog, _) = DialogTestHelpers.CreateUasDialog(layer, new RecordingDialogHandler(), options: options);

        await dialog.SendRequestAsync(dialog.CreateRequest(SipMethod.Info));
        await dialog.SendAckAsync(dialog.CreateAck(5), CancellationToken.None);

        Assert.Equal("flow-7", transactions.Sent[0].Options!.ConnectionId);
        Assert.Equal(SipTransportProtocol.Tcp, transactions.Sent[0].Options!.Transport);
        Assert.Equal("flow-7", transactions.Acks[0].Options!.ConnectionId);
    }

    [Fact]
    public async Task Usages_end_the_dialog_when_the_last_one_ends()
    {
        // RFC 5057: a dialog ends when its last usage ends.
        await using var layer = new SipDialogLayer(new FakeTransactionLayer());
        var handler = new RecordingDialogHandler();
        (SipDialog dialog, _) = DialogTestHelpers.CreateUasDialog(layer, handler);

        await DialogTestHelpers.OnExecutorAsync(dialog.Executor, () =>
        {
            dialog.AddUsage("refer;id=42");
            Assert.True(dialog.RemoveUsage("INVITE"));
            Assert.Equal(SipDialogState.Confirmed, dialog.State);
            Assert.False(dialog.RemoveUsage("INVITE"));
            Assert.True(dialog.RemoveUsage("refer;id=42"));
        });
        await DialogTestHelpers.FlushAsync(dialog.Executor);

        Assert.Equal(SipDialogState.Terminated, dialog.State);
        Assert.Equal(SipDialogTerminationReason.UsagesEnded, Assert.Single(handler.Terminations).Reason);
    }

    [Fact]
    public async Task Closed_set_lingers_answering_late_messages_then_leaves_the_table()
    {
        var time = new ConcurrentManualTime();
        await using var layer = new SipDialogLayer(new FakeTransactionLayer(), new SipDialogLayerOptions { Linger = TimeSpan.FromSeconds(32), TimeProvider = time });
        var handler = new RecordingDialogHandler();
        (SipDialog dialog, _) = DialogTestHelpers.CreateUasDialog(layer, handler, DialogMessages.IncomingInvite(cseq: 1));
        await DialogTestHelpers.OnExecutorAsync(dialog.Executor, () => dialog.Terminate(SipDialogTerminationReason.Ended));
        dialog.Set.Close();

        time.Advance(TimeSpan.FromSeconds(31));
        var lateBye = new FakeServerTransaction(DialogMessages.IncomingInDialog("BYE", 2));
        Assert.True(layer.TryHandleRequest(lateBye));
        Assert.Equal(200, (await lateBye.WaitFinalAsync()).StatusCode);
        Assert.Equal(1, layer.DialogSetCount);

        time.Advance(TimeSpan.FromSeconds(1));
        await dialog.Executor.Completion.WithTimeout();
        Assert.Equal(0, layer.DialogSetCount);
        Assert.Equal(0, layer.DialogCount);
        var afterwards = new FakeServerTransaction(DialogMessages.IncomingInDialog("BYE", 3));
        Assert.True(layer.TryHandleRequest(afterwards));
        Assert.Equal(481, (await afterwards.WaitFinalAsync()).StatusCode);
    }

    [Fact]
    public async Task A_fork_born_while_lingering_restarts_the_linger()
    {
        var time = new ConcurrentManualTime();
        await using var layer = new SipDialogLayer(new FakeTransactionLayer(), new SipDialogLayerOptions { Linger = TimeSpan.FromSeconds(32), TimeProvider = time });
        var handler = new RecordingDialogHandler();
        SipRequest invite = DialogMessages.OutgoingInvite();
        SipDialogSet set = layer.CreateUacDialogSet(invite, handler);
        await DialogTestHelpers.OnExecutorAsync(set.Executor, () => set.ProcessResponse(DialogMessages.IncomingResponse(invite, 200, "a", "<sip:a@192.0.2.1>")));
        set.Close();

        time.Advance(TimeSpan.FromSeconds(30));
        Assert.True(layer.OnUnmatchedResponse(DialogMessages.IncomingResponse(invite, 200, "b", "<sip:b@192.0.2.2>")));
        await DialogTestHelpers.FlushAsync(set.Executor);
        time.Advance(TimeSpan.FromSeconds(30));
        Assert.Equal(1, layer.DialogSetCount);
        Assert.Equal(2, layer.DialogCount);

        time.Advance(TimeSpan.FromSeconds(2));
        await set.Executor.Completion.WithTimeout();
        Assert.Equal(0, layer.DialogSetCount);
        Assert.All(set.Dialogs, dialog => Assert.Equal(SipDialogState.Terminated, dialog.State));
    }

    [Fact]
    public async Task Disposing_the_layer_terminates_every_dialog()
    {
        var layer = new SipDialogLayer(new FakeTransactionLayer());
        var handler = new RecordingDialogHandler();
        (SipDialog dialog, _) = DialogTestHelpers.CreateUasDialog(layer, handler);
        SipDialogSet uac = layer.CreateUacDialogSet(DialogMessages.OutgoingInvite(), handler);

        await layer.DisposeAsync();

        Assert.Equal(SipDialogState.Terminated, dialog.State);
        Assert.Equal(SipDialogTerminationReason.Disposed, dialog.TerminationReason);
        Assert.True(uac.Executor.IsDisposed);
        Assert.Equal(0, layer.DialogSetCount);
        Assert.Contains(handler.Terminations, entry => entry.Reason == SipDialogTerminationReason.Disposed);
        Assert.Throws<ObjectDisposedException>(() => layer.CreateUacDialogSet(DialogMessages.OutgoingInvite(localTag: "late"), handler));
    }

    [Fact]
    public async Task Pjsip_ack_outliving_its_dialog_is_still_sent_with_the_dialogs_route()
    {
        // pjsip dlg_core_test.c:291-347 (dlg_ack_resolve_test): an ACK for a 2xx has no transaction and may still wait for its
        // next hop when the dialog is released; it must still go out (with the dialog's route), and the dialog's end must not
        // break it.
        var transactions = new FakeTransactionLayer();
        var release = new TaskCompletionSource();
        transactions.AckGate = _ => release.Task;
        await using var layer = new SipDialogLayer(transactions);
        SipRequest invite = DialogMessages.OutgoingInvite();
        SipDialogSet set = layer.CreateUacDialogSet(invite, new RecordingDialogHandler());
        SipDialog dialog = (await DialogTestHelpers.OnExecutorAsync(set.Executor, () =>
            set.ProcessResponse(DialogMessages.IncomingResponse(invite, 200, "b", "<sip:b@192.0.2.4>", "Record-Route: <sip:proxy.invalid;lr>")))).Dialog!;

        ValueTask ackSend = dialog.SendAckAsync(dialog.CreateAck(invite.CSeq.Number, invite), CancellationToken.None);
        await set.DisposeAsync();
        Assert.Equal(SipDialogState.Terminated, dialog.State);
        Assert.Equal(0, layer.DialogSetCount);
        release.SetResult();
        await ackSend;

        (SipRequest ack, _) = Assert.Single(transactions.Acks);
        Assert.Equal(["sip:proxy.invalid;lr"], ack.Route.Select(route => route.Uri.ToString()));
        Assert.Equal("sip:b@192.0.2.4", ack.RequestUri.ToString());
    }

    private static SipResponse Challenge(SipRequest request, string challenge)
    {
        SipResponse response = SipResponse.Create(request, 401);
        response.Headers.Add(SipHeaderNames.WwwAuthenticate, challenge);
        return response;
    }
}
