#nullable enable

using System.Collections.Concurrent;

namespace HPD.Media.Sip.Tests.Sessions;

/// <summary>
/// REFER end to end through two INVITE sessions over the loop network with real layers and fake time (design section 13.3,
/// "REFER"): blind and attended transfer, the NOTIFY sequence 100 → 180 → 200, norefersub, the notifier's timeout, REFER
/// without a handler (405), and subscriptions ending with the session. The transfer itself (the new call) is the
/// application's (design section 8.10).
/// </summary>
public sealed class SipReferSessionTests
{
    private static IReadOnlyList<ISipSessionExtensionFactory> Refer() => [new SipReferExtensionFactory()];

    [Fact]
    public async Task BlindTransfer_NotifySequence_100_180_200()
    {
        await using var h = new SessionExtensionHarness(Refer(), Refer());
        (SipInviteSession uac, SipInviteSession uas) = await h.ConnectAsync(new RecordingDescriptions("alice"), new RecordingDescriptions("bob"));
        var received = new ConcurrentQueue<SipReferRequest>();
        uas.ReferHandler = async (request, token) =>
        {
            received.Enqueue(request);
            await request.AcceptAsync(token);
        };

        SipReferProgress progress = await h.WaitAsync(uac.ReferAsync(SipUri.Parse("sip:carol@192.0.2.3"), new SipReferOptions { ReferredBy = uac.LocalParty }).AsTask());
        Assert.Equal(202, progress.Response.StatusCode);
        Assert.True(progress.HasSubscription);
        SipReferRequest request = Assert.Single(received);
        Assert.Equal("sip:carol@192.0.2.3", request.Target.ToString());
        Assert.Null(request.Replaces);
        Assert.Equal(uac.LocalParty.Uri, request.ReferredBy?.Uri);

        await h.PumpUntilAsync(() => progress.LastNotification?.StatusCode == 100);
        await request.NotifyAsync(180);
        await h.PumpUntilAsync(() => progress.LastNotification?.StatusCode == 180);
        await request.NotifyAsync(200);
        SipReferResult result = await h.WaitAsync(progress.Completion);
        Assert.Equal(SipReferOutcome.Succeeded, result.Outcome);

        var statuses = new List<int>();
        await foreach (SipReferNotification notification in progress.ReadNotificationsAsync())
        {
            statuses.Add(notification.StatusCode);
        }

        Assert.Equal([100, 180, 200], statuses);
        IReadOnlyList<SipMessage> notifies = h.Messages(h.Bob, "NOTIFY ");
        Assert.All(notifies, notify => Assert.Equal("refer", notify.Headers.Get(SipHeaderNames.Event)));
        Assert.Equal("terminated;reason=noresource", notifies[^1].Headers.Get(SipHeaderNames.SubscriptionState));

        // The call itself goes on: the subscriptions were usages of the dialog (RFC 5057).
        Assert.Equal(SipInviteSessionState.Confirmed, uac.State);
        Assert.Equal(SipInviteSessionState.Confirmed, uas.State);
    }

    [Fact]
    public async Task AttendedTransfer_CarriesReplaces()
    {
        // RFC 3891 section 6.2; RFC 5589 attended transfer: Refer-To with an embedded Replaces.
        await using var h = new SessionExtensionHarness(Refer(), Refer());
        (SipInviteSession uac, SipInviteSession uas) = await h.ConnectAsync(new RecordingDescriptions("alice"), new RecordingDescriptions("bob"));
        SipReferRequest? received = null;
        uas.ReferHandler = async (request, token) =>
        {
            received = request;
            await request.AcceptAsync(token);
        };

        var replaces = new SipReplaces("consult-1@192.0.2.1", "carol-tag", "alice-tag");
        SipReferProgress progress = await h.WaitAsync(uac.ReferAsync(SipUri.Parse("sip:carol@192.0.2.3"), new SipReferOptions { Replaces = replaces }).AsTask());
        Assert.True(progress.HasSubscription);
        Assert.NotNull(received);
        Assert.Equal(replaces, received.Replaces);
        await received.NotifyAsync(200);
        Assert.Equal(SipReferOutcome.Succeeded, (await h.WaitAsync(progress.Completion)).Outcome);
    }

    [Fact]
    public async Task NoReferSub_IsGranted_WithoutNotifies()
    {
        // RFC 4488.
        await using var h = new SessionExtensionHarness(Refer(), Refer());
        (SipInviteSession uac, SipInviteSession uas) = await h.ConnectAsync(new RecordingDescriptions("alice"), new RecordingDescriptions("bob"));
        uas.ReferHandler = (request, token) => request.AcceptAsync(token);

        SipReferProgress progress = await h.WaitAsync(uac.ReferAsync(SipUri.Parse("sip:carol@192.0.2.3"), new SipReferOptions { NoSubscription = true }).AsTask());
        Assert.False(progress.HasSubscription);
        Assert.Equal("false", progress.Response.Headers.Get(SipHeaderNames.ReferSub));
        Assert.Equal(SipReferOutcome.NoSubscription, (await progress.Completion).Outcome);
        await h.AdvanceAsync(TimeSpan.FromSeconds(2));
        Assert.Empty(h.Sent(h.Bob, "NOTIFY "));
        Assert.Contains("norefersub", h.Messages(h.Alice, "REFER ").Single().Headers.GetAll(SipHeaderNames.Supported));
    }

    [Fact]
    public async Task ReferWithoutHandler_Is405()
    {
        await using var h = new SessionExtensionHarness(Refer(), Refer());
        (SipInviteSession uac, _) = await h.ConnectAsync(new RecordingDescriptions("alice"), new RecordingDescriptions("bob"));
        SipReferProgress progress = await h.WaitAsync(uac.ReferAsync(SipUri.Parse("sip:carol@192.0.2.3")).AsTask());
        Assert.Equal(405, progress.Response.StatusCode);
        Assert.Equal(SipReferOutcome.Rejected, (await progress.Completion).Outcome);
        Assert.Equal(SipInviteSessionState.Confirmed, uac.State);
    }

    [Fact]
    public async Task NotifierTimeout_EndsTheSubscriptionWithTheLastState()
    {
        // The notifier's subscription lasts 60 s (design section 8.10); without a final report it ends with
        // terminated;reason=timeout (RFC 6665 section 4.2.2; pjua/sip_xfer.c:606-627), and the referrer's outcome is Unknown.
        await using var h = new SessionExtensionHarness(Refer(), Refer());
        (SipInviteSession uac, SipInviteSession uas) = await h.ConnectAsync(new RecordingDescriptions("alice"), new RecordingDescriptions("bob"));
        SipReferRequest? received = null;
        uas.ReferHandler = async (request, token) =>
        {
            received = request;
            await request.AcceptAsync(token);
        };

        SipReferProgress progress = await h.WaitAsync(uac.ReferAsync(SipUri.Parse("sip:carol@192.0.2.3"), new SipReferOptions { NotifyTimeout = TimeSpan.FromSeconds(300) }).AsTask());
        await received!.NotifyAsync(183, "Session Progress");
        Assert.True(await h.AdvanceUntilAsync(() => progress.Completion.IsCompleted, TimeSpan.FromSeconds(65), TimeSpan.FromSeconds(1)));
        SipReferResult result = await progress.Completion;
        Assert.Equal(SipReferOutcome.Unknown, result.Outcome);
        Assert.Equal("timeout", result.SubscriptionReason);
        Assert.Equal(183, progress.LastNotification?.StatusCode);
        Assert.True(received.IsSubscriptionTerminated);
    }

    [Fact]
    public async Task SessionEnd_KeepsTheSubscriptionUntilItsFinalNotify()
    {
        // RFC 5057 section 5: a BYE ends the INVITE usage only; the REFER subscription keeps the dialog, so the transfer's
        // progress still reaches the referrer after the call leg is hung up (the usual blind transfer sequence).
        await using var h = new SessionExtensionHarness(Refer(), Refer());
        (SipInviteSession uac, SipInviteSession uas) = await h.ConnectAsync(new RecordingDescriptions("alice"), new RecordingDescriptions("bob"));
        SipReferRequest? received = null;
        uas.ReferHandler = async (request, token) =>
        {
            received = request;
            await request.AcceptAsync(token);
        };

        SipReferProgress progress = await h.WaitAsync(uac.ReferAsync(SipUri.Parse("sip:carol@192.0.2.3")).AsTask());
        await h.WaitAsync(uac.EndAsync().AsTask());
        await h.PumpUntilAsync(() => uas.State == SipInviteSessionState.Terminated);
        Assert.False(progress.Completion.IsCompleted);
        Assert.NotEqual(SipDialogState.Terminated, uac.Dialog!.State);

        await h.WaitAsync(received!.NotifyAsync(200).AsTask());
        SipReferResult result = await h.WaitAsync(progress.Completion);
        Assert.Equal(SipReferOutcome.Succeeded, result.Outcome);
        await h.PumpUntilAsync(() => uac.Dialog!.State == SipDialogState.Terminated && uas.Dialog!.State == SipDialogState.Terminated);
    }

    [Fact]
    public async Task ReferAsync_WithoutTheExtension_Throws()
    {
        await using var h = new SessionExtensionHarness([], []);
        (SipInviteSession uac, _) = await h.ConnectAsync(new RecordingDescriptions("alice"), new RecordingDescriptions("bob"));
        Assert.Throws<InvalidOperationException>(() => uac.ReferAsync(SipUri.Parse("sip:carol@192.0.2.3")));
    }
}
