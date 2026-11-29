#nullable enable

using System.Collections.Concurrent;
using System.Text;
using HPD.Media.Sip.Tests.Dialogs;
using HPD.Media.Tests.Shared;

namespace HPD.Media.Sip.Tests.Sessions;

/// <summary>
/// The REFER machinery on a real dialog (RFC 3515, RFC 6665, RFC 4488, RFC 3891 in Refer-To): both directions, the
/// implicit subscription as a dialog usage, sipfrag NOTIFY progress, Refer-Sub: false, timeouts, NOTIFY failures, and
/// SUBSCRIBE refresh. The dialog layer runs over a recording transaction layer so every message can be inspected; the
/// end-to-end session tests run the same paths through the INVITE session.
/// </summary>
public sealed class SipReferAgentTests
{
    [Theory]
    [InlineData("SIP/2.0 200 OK\r\n", 200, "OK")]
    [InlineData("SIP/2.0 180 Ringing", 180, "Ringing")]
    [InlineData("  SIP/2.0 603 Declined\r\nWarning: 399 x \"y\"\r\n", 603, "Declined")]
    [InlineData("SIP/2.0 100\n", 100, null)]
    [InlineData("sip/2.0 503 Service Unavailable\r\n", 503, "Service Unavailable")]
    public void Sipfrag_StatusLineParses(string body, int status, string? reason)
    {
        Assert.True(SipSipfrag.TryParseStatusLine(Encoding.UTF8.GetBytes(body), out int code, out string? phrase));
        Assert.Equal(status, code);
        Assert.Equal(reason, phrase);
    }

    [Theory]
    [InlineData("")]
    [InlineData("INVITE sip:a@b SIP/2.0")]
    [InlineData("SIP/2.0 99 Low")]
    [InlineData("SIP/2.0 700 High")]
    [InlineData("SIP/2.0 2000 OK")]
    [InlineData("SIP/3.0 200 OK")]
    public void Sipfrag_RejectsWhatIsNotAStatusLine(string body) =>
        Assert.False(SipSipfrag.TryParseStatusLine(Encoding.UTF8.GetBytes(body), out _, out _));

    [Fact]
    public void Sipfrag_Creates_StatusLineWithVersion()
    {
        SipBody body = SipSipfrag.Create(180, null);
        Assert.Equal("message/sipfrag;version=2.0", body.ContentType);
        Assert.Equal("SIP/2.0 180 Ringing\r\n", body.GetText());
        Assert.Throws<ArgumentException>(() => SipSipfrag.Create(200, "a\r\nb"));
    }

    [Fact]
    public async Task Blind_Refer_NotifySequence_100_180_200_Succeeds_AndReleasesTheUsage()
    {
        await using var h = await ReferHarness.CreateAsync();
        Task<SipReferProgress> sending = h.Agent.SendAsync(h.Dialog, SipUri.Parse("sip:carol@chicago.com"), new SipReferOptions { ReferredBy = SipNameAddress.Parse("<sip:bob@biloxi.com>") }, CancellationToken.None).AsTask();
        FakeClientTransaction refer = await h.Transactions.NextSentAsync();
        Assert.Equal(SipMethod.Refer, refer.Request.Method);
        Assert.Equal("<sip:carol@chicago.com>", refer.Request.Headers.Get(SipHeaderNames.ReferTo));
        Assert.Equal("<sip:bob@biloxi.com>", refer.Request.Headers.Get(SipHeaderNames.ReferredBy));
        Assert.False(refer.Request.Headers.Contains(SipHeaderNames.ReferSub));
        Assert.True(h.Dialog.HasUsage("refer-subscriber;id=" + refer.Request.CSeq.Number));

        refer.Respond(202, toTag: null);
        SipReferProgress progress = await sending.WithTimeout();
        Assert.True(progress.HasSubscription);
        await using IAsyncEnumerator<SipReferNotification> reports = progress.ReadNotificationsAsync().GetAsyncEnumerator();

        Assert.Equal(200, await h.NotifyAsync(1, "active;expires=60", "SIP/2.0 100 Trying"));
        Assert.Equal(200, await h.NotifyAsync(2, "active;expires=60", "SIP/2.0 180 Ringing"));
        Assert.Equal(200, await h.NotifyAsync(3, "terminated;reason=noresource", "SIP/2.0 200 OK"));

        int[] statuses = new int[3];
        for (int i = 0; i < 3; i++)
        {
            Assert.True(await reports.MoveNextAsync());
            statuses[i] = reports.Current.StatusCode;
        }

        Assert.Equal([100, 180, 200], statuses);
        Assert.False(await reports.MoveNextAsync());
        SipReferResult result = await progress.Completion.WithTimeout();
        Assert.Equal(SipReferOutcome.Succeeded, result.Outcome);
        Assert.Equal(200, result.FinalStatus);
        Assert.Equal("noresource", result.SubscriptionReason);
        Assert.False(h.Dialog.HasUsage("refer-subscriber;id=" + refer.Request.CSeq.Number));
        Assert.Equal(SipDialogState.Confirmed, h.Dialog.State);
    }

    [Fact]
    public async Task Attended_Refer_EmbedsReplaces_AndFailureIsReported()
    {
        await using var h = await ReferHarness.CreateAsync();
        var replaces = new SipReplaces("12345@192.168.118.3", "12345", "5432", EarlyOnly: false);
        Task<SipReferProgress> sending = h.Agent.SendAsync(h.Dialog, SipUri.Parse("sip:dave@denver.example.org"), new SipReferOptions { Replaces = replaces }, CancellationToken.None).AsTask();
        FakeClientTransaction refer = await h.Transactions.NextSentAsync();

        // RFC 3891 section 6.2: the Replaces header travels escaped in the Refer-To URI and parses back.
        Assert.True(refer.Request.Headers.TryGet(SipHeaderFields.ReferTo, out SipReferTo? referTo));
        Assert.Contains("?Replaces=", referTo.ToString(), StringComparison.Ordinal);
        Assert.Equal(replaces, referTo.Replaces);
        Assert.True(SipReferTo.TryParse(referTo.ToString(), out SipReferTo? reparsed));
        Assert.Equal(replaces, reparsed.Replaces);

        refer.Respond(202, toTag: null);
        SipReferProgress progress = await sending.WithTimeout();
        Assert.Equal(200, await h.NotifyAsync(5, "terminated;reason=noresource", "SIP/2.0 503 Service Unavailable"));
        SipReferResult result = await progress.Completion.WithTimeout();
        Assert.Equal(SipReferOutcome.Failed, result.Outcome);
        Assert.Equal(503, result.FinalStatus);
    }

    [Fact]
    public async Task NotifyBeforeThe2xx_IsAccepted()
    {
        // RFC 3515 section 2.4.4: the referrer MUST be prepared to receive a NOTIFY before the REFER transaction completes.
        await using var h = await ReferHarness.CreateAsync();
        Task<SipReferProgress> sending = h.Agent.SendAsync(h.Dialog, SipUri.Parse("sip:carol@chicago.com"), null, CancellationToken.None).AsTask();
        FakeClientTransaction refer = await h.Transactions.NextSentAsync();
        Assert.Equal(200, await h.NotifyAsync(1, "active;expires=60", "SIP/2.0 100 Trying"));
        refer.Respond(202, toTag: null);
        SipReferProgress progress = await sending.WithTimeout();
        Assert.Equal(100, progress.LastNotification?.StatusCode);
        Assert.False(progress.Completion.IsCompleted);
    }

    [Fact]
    public async Task NoSubscription_RequestedAndGranted()
    {
        // RFC 4488 section 4.
        await using var h = await ReferHarness.CreateAsync();
        Task<SipReferProgress> sending = h.Agent.SendAsync(h.Dialog, SipUri.Parse("sip:carol@chicago.com"), new SipReferOptions { NoSubscription = true }, CancellationToken.None).AsTask();
        FakeClientTransaction refer = await h.Transactions.NextSentAsync();
        Assert.Equal("false", refer.Request.Headers.Get(SipHeaderNames.ReferSub));
        Assert.Contains("norefersub", refer.Request.Headers.GetAll(SipHeaderNames.Supported));
        refer.Respond(202, response => response.Headers.Set(SipHeaderNames.ReferSub, "false"), toTag: null);

        SipReferProgress progress = await sending.WithTimeout();
        Assert.False(progress.HasSubscription);
        Assert.Equal(SipReferOutcome.NoSubscription, (await progress.Completion.WithTimeout()).Outcome);
        Assert.Equal(0, h.Agent.ActiveSubscriptionCount);
    }

    [Fact]
    public async Task NoSubscription_RequestedButNotGranted_KeepsTheSubscription()
    {
        await using var h = await ReferHarness.CreateAsync();
        Task<SipReferProgress> sending = h.Agent.SendAsync(h.Dialog, SipUri.Parse("sip:carol@chicago.com"), new SipReferOptions { NoSubscription = true }, CancellationToken.None).AsTask();
        (await h.Transactions.NextSentAsync()).Respond(202, toTag: null);
        SipReferProgress progress = await sending.WithTimeout();
        Assert.True(progress.HasSubscription);
        Assert.False(progress.Completion.IsCompleted);
    }

    [Fact]
    public async Task RejectedRefer_CompletesRejected_AndReleasesTheUsage()
    {
        await using var h = await ReferHarness.CreateAsync();
        Task<SipReferProgress> sending = h.Agent.SendAsync(h.Dialog, SipUri.Parse("sip:carol@chicago.com"), null, CancellationToken.None).AsTask();
        FakeClientTransaction refer = await h.Transactions.NextSentAsync();
        refer.Respond(603, toTag: null);
        SipReferProgress progress = await sending.WithTimeout();
        SipReferResult result = await progress.Completion.WithTimeout();
        Assert.Equal(SipReferOutcome.Rejected, result.Outcome);
        Assert.Equal(603, result.FinalStatus);
        Assert.False(h.Dialog.HasUsage("refer-subscriber;id=" + refer.Request.CSeq.Number));
    }

    [Fact]
    public async Task NoFinalNotify_TimesOutUnknown()
    {
        await using var h = await ReferHarness.CreateAsync();
        Task<SipReferProgress> sending = h.Agent.SendAsync(h.Dialog, SipUri.Parse("sip:carol@chicago.com"), new SipReferOptions { NotifyTimeout = TimeSpan.FromSeconds(60) }, CancellationToken.None).AsTask();
        (await h.Transactions.NextSentAsync()).Respond(202, toTag: null);
        SipReferProgress progress = await sending.WithTimeout();
        await h.AdvanceAsync(TimeSpan.FromSeconds(59));
        Assert.False(progress.Completion.IsCompleted);
        await h.AdvanceAsync(TimeSpan.FromSeconds(1));
        SipReferResult result = await progress.Completion.WithTimeout();
        Assert.Equal(SipReferOutcome.Unknown, result.Outcome);
        Assert.Equal("timeout", result.SubscriptionReason);
    }

    [Fact]
    public async Task NotifyExpires_ExtendsTheSubscription()
    {
        await using var h = await ReferHarness.CreateAsync();
        Task<SipReferProgress> sending = h.Agent.SendAsync(h.Dialog, SipUri.Parse("sip:carol@chicago.com"), null, CancellationToken.None).AsTask();
        (await h.Transactions.NextSentAsync()).Respond(202, toTag: null);
        SipReferProgress progress = await sending.WithTimeout();
        Assert.Equal(200, await h.NotifyAsync(1, "active;expires=600", "SIP/2.0 180 Ringing"));
        await h.AdvanceAsync(TimeSpan.FromSeconds(300));
        Assert.False(progress.Completion.IsCompleted);
        await h.AdvanceAsync(TimeSpan.FromSeconds(300));
        Assert.Equal(SipReferOutcome.Unknown, (await progress.Completion.WithTimeout()).Outcome);
    }

    [Fact]
    public async Task NotifyChecks_MissingStateIs400_UnknownIdIs481_OtherPackagesAreNotOurs()
    {
        await using var h = await ReferHarness.CreateAsync();
        Assert.Equal(481, await h.NotifyAsync(1, "active", "SIP/2.0 100 Trying"));
        Task<SipReferProgress> sending = h.Agent.SendAsync(h.Dialog, SipUri.Parse("sip:carol@chicago.com"), null, CancellationToken.None).AsTask();
        FakeClientTransaction refer = await h.Transactions.NextSentAsync();
        refer.Respond(202, toTag: null);
        await sending.WithTimeout();

        Assert.Equal(400, await h.NotifyAsync(2, null, "SIP/2.0 100 Trying"));
        Assert.Equal(481, await h.NotifyAsync(3, "active", "SIP/2.0 100 Trying", eventValue: "refer;id=" + (refer.Request.CSeq.Number + 99)));
        Assert.Equal(200, await h.NotifyAsync(4, "active", "SIP/2.0 100 Trying", eventValue: "refer;id=" + refer.Request.CSeq.Number));
        Assert.Equal(400, await h.NotifyAsync(5, "active", "SIP/2.0 100 Trying", eventValue: null));
        Assert.Equal(-1, await h.NotifyAsync(6, "active", "x", eventValue: "dialog"));
    }

    [Fact]
    public async Task Unsubscribe_SendsSubscribeExpires0()
    {
        await using var h = await ReferHarness.CreateAsync();
        Task<SipReferProgress> sending = h.Agent.SendAsync(h.Dialog, SipUri.Parse("sip:carol@chicago.com"), null, CancellationToken.None).AsTask();
        FakeClientTransaction refer = await h.Transactions.NextSentAsync();
        refer.Respond(202, toTag: null);
        SipReferProgress progress = await sending.WithTimeout();

        Task unsubscribing = progress.UnsubscribeAsync().AsTask();
        FakeClientTransaction subscribe = await h.Transactions.NextSentAsync();
        Assert.Equal(SipMethod.Subscribe, subscribe.Request.Method);
        Assert.Equal("refer;id=" + refer.Request.CSeq.Number, subscribe.Request.Headers.Get(SipHeaderNames.Event));
        Assert.Equal("0", subscribe.Request.Headers.Get(SipHeaderNames.Expires));
        subscribe.Respond(200, toTag: null);
        await unsubscribing.WithTimeout();
        Assert.Equal(200, await h.NotifyAsync(9, "terminated;reason=timeout", "SIP/2.0 180 Ringing"));
        SipReferResult result = await progress.Completion.WithTimeout();
        Assert.Equal(SipReferOutcome.Unknown, result.Outcome);
        Assert.Equal("timeout", result.SubscriptionReason);
    }

    [Fact]
    public async Task ReceivedRefer_WithoutHandler_IsLeftToTheSession()
    {
        await using var h = await ReferHarness.CreateAsync(handler: null);
        Assert.Equal(-1, await h.ReceiveReferAsync(2, "Refer-To: <sip:carol@chicago.com>"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Refer-To: <sip:carol@chicago.com>\nRefer-To: <sip:dave@denver.com>")]
    [InlineData("Refer-To: not a uri at all <")]
    [InlineData("Refer-To: <sip:carol@chicago.com>\nRefer-Sub: maybe")]
    public async Task ReceivedRefer_Malformed_Is400(string? headers)
    {
        // RFC 3515 section 2.4.2: zero or more than one Refer-To is 400.
        await using var h = await ReferHarness.CreateAsync();
        Assert.Equal(400, await h.ReceiveReferAsync(2, headers));
        Assert.Empty(h.Received);
    }

    [Fact]
    public async Task ReceivedRefer_Accept_SendsNotifies_100_180_200_AndEndsTheUsage()
    {
        await using var h = await ReferHarness.CreateAsync();
        Assert.Equal(-2, await h.ReceiveReferAsync(10, "Refer-To: <sip:carol@chicago.com?Replaces=abc%40host%3Bto-tag%3D1%3Bfrom-tag%3D2>\nReferred-By: <sip:alice@atlanta.com>"));
        SipReferRequest request = Assert.Single(h.Received);
        Assert.Equal("sip:carol@chicago.com", request.Target.WithHeaders(SipParameters.Empty).ToString());
        Assert.Equal(new SipReplaces("abc@host", "1", "2"), request.Replaces);
        Assert.Equal("sip:alice@atlanta.com", request.ReferredBy?.Uri.ToString());

        await request.AcceptAsync();
        SipResponse accepted = await h.LastServer.WaitFinalAsync();
        Assert.Equal(202, accepted.StatusCode);
        Assert.True(h.Dialog.HasUsage("refer-notifier;id=10"));

        FakeClientTransaction first = await h.Transactions.NextSentAsync();
        AssertNotify(first.Request, "refer", "active;expires=60", "SIP/2.0 100 Trying\r\n");
        await request.NotifyAsync(180);
        await Task.Delay(50);
        Assert.Single(h.Transactions.Sent);   // one NOTIFY at a time
        first.Respond(200, toTag: null);

        FakeClientTransaction ringing = await h.Transactions.NextSentAsync();
        AssertNotify(ringing.Request, "refer", "active;expires=60", "SIP/2.0 180 Ringing\r\n");
        Assert.True(ringing.Request.CSeq.Number > first.Request.CSeq.Number);
        await request.NotifyAsync(200);
        ringing.Respond(200, toTag: null);

        FakeClientTransaction done = await h.Transactions.NextSentAsync();
        AssertNotify(done.Request, "refer", "terminated;reason=noresource", "SIP/2.0 200 OK\r\n");
        await Assert.ThrowsAsync<InvalidOperationException>(() => request.NotifyAsync(200).AsTask());
        done.Respond(200, toTag: null);
        await DialogTestHelpers.WaitUntilAsync(() => !h.Dialog.HasUsage("refer-notifier;id=10"));
        Assert.True(request.IsSubscriptionTerminated);
    }

    [Fact]
    public async Task SecondReferInADialog_NotifiesWithId()
    {
        // RFC 3515 section 2.4.6.
        await using var h = await ReferHarness.CreateAsync();
        await h.ReceiveReferAsync(10, "Refer-To: <sip:carol@chicago.com>");
        await h.Received.Single().AcceptAsync();
        FakeClientTransaction first = await h.Transactions.NextSentAsync();
        Assert.Equal("refer", first.Request.Headers.Get(SipHeaderNames.Event));
        first.Respond(200, toTag: null);

        await h.ReceiveReferAsync(11, "Refer-To: <sip:dave@denver.com>");
        await h.Received.Last().AcceptAsync();
        FakeClientTransaction second = await h.Transactions.NextSentAsync();
        Assert.Equal("refer;id=11", second.Request.Headers.Get(SipHeaderNames.Event));
    }

    [Fact]
    public async Task ReceivedRefer_WithReferSubFalse_AcceptsWithoutSubscription()
    {
        await using var h = await ReferHarness.CreateAsync();
        await h.ReceiveReferAsync(10, "Refer-To: <sip:carol@chicago.com>\nRefer-Sub: false\nSupported: norefersub");
        SipReferRequest request = h.Received.Single();
        Assert.True(request.NoSubscription);
        await request.AcceptAsync();
        SipResponse accepted = await h.LastServer.WaitFinalAsync();
        Assert.Equal(202, accepted.StatusCode);
        Assert.Equal("false", accepted.Headers.Get(SipHeaderNames.ReferSub));
        await request.NotifyAsync(200);
        await Task.Delay(50);
        Assert.Empty(h.Transactions.Sent);
        Assert.False(h.Dialog.HasUsage("refer-notifier;id=10"));
    }

    [Fact]
    public async Task ReceivedRefer_Reject_And_DoubleAnswerThrows()
    {
        await using var h = await ReferHarness.CreateAsync();
        await h.ReceiveReferAsync(10, "Refer-To: <sip:carol@chicago.com>");
        SipReferRequest request = h.Received.Single();
        await request.RejectAsync(403);
        Assert.Equal(403, (await h.LastServer.WaitFinalAsync()).StatusCode);
        await Assert.ThrowsAsync<InvalidOperationException>(() => request.AcceptAsync().AsTask());
        await Assert.ThrowsAsync<InvalidOperationException>(() => request.NotifyAsync(100).AsTask());
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => request.RejectAsync(200).AsTask());
    }

    [Fact]
    public async Task Notifier_ExpiresWithoutFinal_SendsTerminatedTimeout()
    {
        // RFC 6665 section 4.2.2; pjua/sip_xfer.c:606-627 (terminated with the last state on server timeout).
        await using var h = await ReferHarness.CreateAsync();
        await h.ReceiveReferAsync(10, "Refer-To: <sip:carol@chicago.com>");
        SipReferRequest request = h.Received.Single();
        await request.AcceptAsync();
        (await h.Transactions.NextSentAsync()).Respond(200, toTag: null);
        await request.NotifyAsync(180);
        FakeClientTransaction ringing = await h.Transactions.NextSentAsync();
        ringing.Respond(200, toTag: null);

        await h.AdvanceAsync(TimeSpan.FromSeconds(60));
        FakeClientTransaction last = await h.Transactions.NextSentAsync();
        AssertNotify(last.Request, "refer", "terminated;reason=timeout", "SIP/2.0 180 Ringing\r\n");
        last.Respond(200, toTag: null);
        await DialogTestHelpers.WaitUntilAsync(() => !h.Dialog.HasUsage("refer-notifier;id=10"));
    }

    [Theory]
    [InlineData(481)]
    [InlineData(408)]
    [InlineData(489)]
    public async Task Notifier_NotifyFailure_EndsTheSubscription(int status)
    {
        // RFC 6665 section 4.2.2: these responses remove the subscription.
        await using var h = await ReferHarness.CreateAsync();
        await h.ReceiveReferAsync(10, "Refer-To: <sip:carol@chicago.com>");
        SipReferRequest request = h.Received.Single();
        await request.AcceptAsync();
        FakeClientTransaction first = await h.Transactions.NextSentAsync();
        if (status == 408)
        {
            first.Fail(SipClientTransactionFailure.Timeout);
        }
        else
        {
            first.Respond(status, toTag: null);
        }

        await DialogTestHelpers.WaitUntilAsync(() => request.IsSubscriptionTerminated && !h.Dialog.HasUsage("refer-notifier;id=10"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => request.NotifyAsync(200).AsTask());
    }

    [Fact]
    public async Task Subscribe_RefreshesOrEndsTheSubscription_AndUnknownIs403()
    {
        // RFC 3515 section 2.4.4 (403 for a refer subscription that does not exist); RFC 6665 section 4.2.1.
        await using var h = await ReferHarness.CreateAsync();
        Assert.Equal(403, await h.ReceiveAsync("SUBSCRIBE", 5, "Event: refer\nExpires: 60"));

        await h.ReceiveReferAsync(10, "Refer-To: <sip:carol@chicago.com>");
        SipReferRequest request = h.Received.Single();
        await request.AcceptAsync();
        (await h.Transactions.NextSentAsync()).Respond(200, toTag: null);

        Assert.Equal(200, await h.ReceiveAsync("SUBSCRIBE", 11, "Event: refer\nExpires: 30"));
        Assert.Equal("30", h.LastServer.Responses.Last().Headers.Get(SipHeaderNames.Expires));
        FakeClientTransaction current = await h.Transactions.NextSentAsync();
        AssertNotify(current.Request, "refer", "active;expires=30", "SIP/2.0 100 Trying\r\n");
        current.Respond(200, toTag: null);

        Assert.Equal(200, await h.ReceiveAsync("SUBSCRIBE", 12, "Event: refer\nExpires: 0"));
        FakeClientTransaction final = await h.Transactions.NextSentAsync();
        Assert.StartsWith("terminated", final.Request.Headers.Get(SipHeaderNames.SubscriptionState), StringComparison.Ordinal);
        final.Respond(200, toTag: null);
        await DialogTestHelpers.WaitUntilAsync(() => !h.Dialog.HasUsage("refer-notifier;id=10"));
    }

    [Fact]
    public async Task Usage_KeepsTheDialogAfterTheInviteUsageEnds_UntilTheSubscriptionEnds()
    {
        // RFC 5057: the dialog lasts until its last usage ends; the transferor's BYE does not cut the NOTIFY path.
        await using var h = await ReferHarness.CreateAsync();
        Task<SipReferProgress> sending = h.Agent.SendAsync(h.Dialog, SipUri.Parse("sip:carol@chicago.com"), null, CancellationToken.None).AsTask();
        (await h.Transactions.NextSentAsync()).Respond(202, toTag: null);
        SipReferProgress progress = await sending.WithTimeout();

        await DialogTestHelpers.OnExecutorAsync(h.Dialog.Executor, () => h.Dialog.RemoveUsage("INVITE"));
        Assert.Equal(SipDialogState.Confirmed, h.Dialog.State);
        Assert.Equal(200, await h.NotifyAsync(1, "terminated;reason=noresource", "SIP/2.0 200 OK"));
        Assert.Equal(SipReferOutcome.Succeeded, (await progress.Completion.WithTimeout()).Outcome);
        Assert.Equal(SipDialogState.Terminated, h.Dialog.State);
    }

    [Fact]
    public async Task DialogTermination_EndsSubscriptions()
    {
        await using var h = await ReferHarness.CreateAsync();
        Task<SipReferProgress> sending = h.Agent.SendAsync(h.Dialog, SipUri.Parse("sip:carol@chicago.com"), null, CancellationToken.None).AsTask();
        (await h.Transactions.NextSentAsync()).Respond(202, toTag: null);
        SipReferProgress progress = await sending.WithTimeout();
        Assert.Equal(200, await h.NotifyAsync(1, "active", "SIP/2.0 180 Ringing"));
        await DialogTestHelpers.OnExecutorAsync(h.Dialog.Executor, () =>
        {
            h.Dialog.Terminate(SipDialogTerminationReason.ErrorResponse);
            h.Agent.OnDialogTerminated(h.Dialog);
        });

        SipReferResult result = await progress.Completion.WithTimeout();
        Assert.Equal(SipReferOutcome.Unknown, result.Outcome);
        Assert.Equal("dialog-terminated", result.SubscriptionReason);
    }

    [Fact]
    public async Task ReplacesLookup_FollowsPjsipRules()
    {
        // RFC 3891 section 3; pjua/sip_replaces.c:249-318 (design section 8.10): no dialog 481, terminated 603,
        // early-only on a confirmed dialog 486, an early dialog the local side did not originate 481.
        await using var layer = new SipDialogLayer(new FakeTransactionLayer());
        var handler = new RecordingDialogHandler();
        (SipDialog confirmed, _) = DialogTestHelpers.CreateUasDialog(layer, handler);
        string callId = confirmed.Id.CallId;

        Assert.True(layer.TryFindForReplaces(new SipReplaces(callId, "uas-tag", "1928301774"), out SipDialog? found, out _));
        Assert.Same(confirmed, found);
        Assert.False(layer.TryFindForReplaces(new SipReplaces(callId, "uas-tag", "1928301774", EarlyOnly: true), out _, out int status));
        Assert.Equal(486, status);
        Assert.False(layer.TryFindForReplaces(new SipReplaces(callId, "nobody", "1928301774"), out _, out status));
        Assert.Equal(481, status);

        (SipDialog early, _) = DialogTestHelpers.CreateUasDialog(layer, handler, DialogMessages.IncomingInvite(fromTag: "early-caller"), status: 180, toTag: "early-local");
        Assert.False(layer.TryFindForReplaces(new SipReplaces(callId, "early-local", "early-caller"), out _, out status));
        Assert.Equal(481, status);

        await DialogTestHelpers.OnExecutorAsync(confirmed.Executor, () => confirmed.Terminate(SipDialogTerminationReason.Ended));
        Assert.False(layer.TryFindForReplaces(new SipReplaces(callId, "uas-tag", "1928301774"), out _, out status));
        Assert.Equal(603, status);

        // The header parses from the escaped Refer-To URI header of an attended transfer (RFC 3891 section 6.2).
        Assert.True(SipReferTo.TryParse("<sip:carol@chicago.com?Replaces=" + Uri.EscapeDataString(callId + ";to-tag=a;from-tag=b;early-only") + ">", out SipReferTo? referTo));
        Assert.Equal(new SipReplaces(callId, "a", "b", EarlyOnly: true), referTo.Replaces);
    }

    private static void AssertNotify(SipRequest notify, string eventValue, string state, string body)
    {
        Assert.Equal(SipMethod.Notify, notify.Method);
        Assert.Equal(eventValue, notify.Headers.Get(SipHeaderNames.Event));
        Assert.Equal(state, notify.Headers.Get(SipHeaderNames.SubscriptionState));
        Assert.Equal("message/sipfrag;version=2.0", notify.Headers.Get(SipHeaderNames.ContentType));
        Assert.Equal(body, Encoding.UTF8.GetString(notify.Body.Span));
    }

    /// <summary>A confirmed user agent server dialog with the agent wired as its request handler.</summary>
    private sealed class ReferHarness : IAsyncDisposable
    {
        private readonly ManualTimeProvider time = new(DateTimeOffset.UnixEpoch);
        private readonly ConcurrentDictionary<SipRequest, TaskCompletionSource<int>> handled = new();
        private SipDialogLayer layer = null!;

        public FakeTransactionLayer Transactions { get; } = new();

        public SipReferAgent Agent { get; private set; } = null!;

        public SipDialog Dialog { get; private set; } = null!;

        public ConcurrentQueue<SipReferRequest> Received { get; } = new();

        public FakeServerTransaction LastServer { get; private set; } = null!;

        public bool HasHandler { get; private init; }

        public static Task<ReferHarness> CreateAsync() => CreateAsync(handler: true);

        public static async Task<ReferHarness> CreateAsync(bool? handler)
        {
            var harness = new ReferHarness { HasHandler = handler == true };
            harness.layer = new SipDialogLayer(harness.Transactions, new SipDialogLayerOptions { TimeProvider = harness.time });
            harness.Agent = new SipReferAgent(new SipTimerOptions(), harness.time);
            var dialogHandler = new RecordingDialogHandler { OnRequest = harness.OnRequestAsync };
            (harness.Dialog, _) = DialogTestHelpers.CreateUasDialog(harness.layer, dialogHandler, DialogMessages.IncomingInvite(cseq: 1));
            await DialogTestHelpers.FlushAsync(harness.Dialog.Executor);
            return harness;
        }

        /// <summary>Delivers a NOTIFY; returns its status, or -1 when the agent left it to the session.</summary>
        public Task<int> NotifyAsync(uint cseq, string? state, string body, string? eventValue = "refer")
        {
            string extra =
                (eventValue is null ? string.Empty : "Event: " + eventValue + "\n") +
                (state is null ? string.Empty : "Subscription-State: " + state + "\n") +
                "Content-Type: message/sipfrag;version=2.0";
            return ReceiveAsync("NOTIFY", cseq + 1000, extra, body);
        }

        /// <summary>Delivers a REFER; returns its status, -1 when left to the session, -2 when the handler kept it pending.</summary>
        public Task<int> ReceiveReferAsync(uint cseq, string? headers) => ReceiveAsync("REFER", cseq, headers ?? string.Empty);

        public async Task<int> ReceiveAsync(string method, uint cseq, string extra, string? body = null)
        {
            string text =
                $"{method} sip:bob@192.0.2.4 SIP/2.0\n" +
                $"Via: SIP/2.0/UDP pc33.atlanta.com;branch=z9hG4bK{method.ToLowerInvariant()}{cseq}\n" +
                "Max-Forwards: 70\n" +
                "To: Bob <sip:bob@biloxi.com>;tag=uas-tag\n" +
                "From: Alice <sip:alice@atlanta.com>;tag=1928301774\n" +
                $"Call-ID: {DialogMessages.CallId}\n" +
                $"CSeq: {cseq} {method}\n" +
                "Contact: <sip:alice@pc33.atlanta.com>\n" +
                (extra.Length == 0 ? string.Empty : extra + "\n") +
                $"Content-Length: {(body is null ? 0 : Encoding.UTF8.GetByteCount(body))}\n\n" +
                (body ?? string.Empty);
            SipRequest request = DialogMessages.ParseRequest(text);
            var server = new FakeServerTransaction(request, toTag: "uas-tag");
            LastServer = server;
            var outcome = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            handled[request] = outcome;
            Assert.True(layer.TryHandleRequest(server));
            int result = await outcome.Task.WithTimeout();
            if (result == 0)
            {
                return server.Final.IsCompleted ? (await server.Final).StatusCode : -2;
            }

            return result;
        }

        public async Task AdvanceAsync(TimeSpan by)
        {
            await DialogTestHelpers.FlushAsync(Dialog.Executor);
            time.Advance(by);
            await DialogTestHelpers.FlushAsync(Dialog.Executor);
        }

        public async ValueTask DisposeAsync()
        {
            Agent.Dispose();
            await layer.DisposeAsync();
        }

        private async ValueTask OnRequestAsync(SipDialog dialog, ISipServerTransaction transaction, CancellationToken token)
        {
            Func<SipReferRequest, CancellationToken, ValueTask>? handler = HasHandler
                ? (request, _) =>
                {
                    Received.Enqueue(request);
                    return ValueTask.CompletedTask;
                }
                : null;
            bool taken = await Agent.TryHandleRequestAsync(dialog, transaction, handler, token);
            handled[transaction.Request].TrySetResult(taken ? 0 : -1);
        }
    }
}
