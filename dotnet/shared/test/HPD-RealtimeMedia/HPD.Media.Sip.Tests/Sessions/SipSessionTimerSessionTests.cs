#nullable enable

namespace HPD.Media.Sip.Tests.Sessions;

/// <summary>
/// RFC 4028 end to end: two INVITE sessions over the loop network with real layers and fake time (design section 13.3,
/// "Session timers"): 422 then success, refresher UAC and UAS, UPDATE refresh when allowed, re-INVITE refresh otherwise,
/// refreshee expiry BYE at SE - min(32, SE/3), a refresh blocked by a pending offer retried, and 421.
/// </summary>
public sealed class SipSessionTimerSessionTests
{
    private static SipSessionTimerExtensionFactory Timers(
        SipSessionTimerMode mode = SipSessionTimerMode.Supported,
        int sessionExpires = 90,
        int minSE = 90,
        SipSessionRefresher preferred = SipSessionRefresher.Uac) =>
        new(new SipSessionTimerOptions
        {
            Mode = mode,
            SessionExpires = TimeSpan.FromSeconds(sessionExpires),
            MinSE = TimeSpan.FromSeconds(minSE),
            PreferredRefresher = preferred
        });

    [Fact]
    public async Task Response422_IsRetriedWithTheRaisedInterval_ThenConnects()
    {
        // RFC 4028 sections 6, 7.3, 7.4, 9; pjua/sip_timer.c:772-831 and 1089-1093.
        await using var h = new SessionExtensionHarness([Timers(SipSessionTimerMode.Request)], [Timers(minSE: 120, sessionExpires: 1800)]);
        await h.ConnectAsync(new RecordingDescriptions("alice"), new RecordingDescriptions("bob"));

        IReadOnlyList<SipMessage> invites = h.Messages(h.Alice, "INVITE ");
        Assert.Equal(2, invites.Select(m => m.CSeq.Number).Distinct().Count());
        Assert.Equal("90", invites[0].Headers.Get(SipHeaderNames.SessionExpires));
        SipMessage rejected = Assert.Single(h.Messages(h.Bob, "SIP/2.0 422"));
        Assert.Equal("120", rejected.Headers.Get(SipHeaderNames.MinSE));
        SipMessage retry = invites.Last();
        Assert.Equal(invites[0].CSeq.Number + 1, retry.CSeq.Number);
        Assert.Equal(invites[0].CallId, retry.CallId);
        Assert.Equal("120", retry.Headers.Get(SipHeaderNames.SessionExpires));
        Assert.Equal("120", retry.Headers.Get(SipHeaderNames.MinSE));

        SipMessage ok = h.Messages(h.Bob, "SIP/2.0 200").First(m => m.CSeq.Method == SipMethod.Invite);
        Assert.Equal("120;refresher=uac", ok.Headers.Get(SipHeaderNames.SessionExpires));
        Assert.Contains("timer", ok.Headers.GetAll(SipHeaderNames.Require));
    }

    [Fact]
    public async Task UacRefresher_RefreshesWithUpdateAtHalfTheInterval_AndEachRefreshResetsTheTimer()
    {
        await using var h = new SessionExtensionHarness([Timers(SipSessionTimerMode.Request)], [Timers()]);
        (SipInviteSession uac, SipInviteSession uas) = await h.ConnectAsync(new RecordingDescriptions("alice"), new RecordingDescriptions("bob"));
        TimeSpan connected = h.Clock.Elapsed;

        await h.AdvanceAsync(TimeSpan.FromSeconds(44), TimeSpan.FromSeconds(1));
        Assert.Empty(h.Sent(h.Alice, "UPDATE "));
        await h.AdvanceAsync(TimeSpan.FromSeconds(2), TimeSpan.FromMilliseconds(250));
        SipMessage update = Assert.Single(h.Messages(h.Alice, "UPDATE "));
        Assert.True(update.Body.IsEmpty);
        Assert.Equal("90;refresher=uac", update.Headers.Get(SipHeaderNames.SessionExpires));
        Assert.Equal("90", update.Headers.Get(SipHeaderNames.MinSE));
        SipMessage ok = h.Messages(h.Bob, "SIP/2.0 200").Last(m => m.CSeq.Method == SipMethod.Update);
        Assert.Equal("90;refresher=uac", ok.Headers.Get(SipHeaderNames.SessionExpires));

        // The next refresh is half an interval after this one, and the refreshee did not end the session at 60 s.
        await h.AdvanceAsync(TimeSpan.FromSeconds(46), TimeSpan.FromSeconds(1));
        Assert.Equal(2, h.Sent(h.Alice, "UPDATE ").Count);
        Assert.Equal(SipInviteSessionState.Confirmed, uas.State);
        Assert.Equal(SipInviteSessionState.Confirmed, uac.State);
        Assert.Empty(h.Sent(h.Bob, "BYE "));
        Assert.True(h.Clock.Elapsed - connected > TimeSpan.FromSeconds(90));
    }

    [Fact]
    public async Task UasRefresher_RefreshesItself()
    {
        await using var h = new SessionExtensionHarness([Timers(SipSessionTimerMode.Request)], [Timers(preferred: SipSessionRefresher.Uas)]);
        await h.ConnectAsync(new RecordingDescriptions("alice"), new RecordingDescriptions("bob"));
        SipMessage ok = h.Messages(h.Bob, "SIP/2.0 200").First(m => m.CSeq.Method == SipMethod.Invite);
        Assert.Equal("90;refresher=uas", ok.Headers.Get(SipHeaderNames.SessionExpires));

        await h.AdvanceAsync(TimeSpan.FromSeconds(46), TimeSpan.FromSeconds(1));
        SipMessage update = Assert.Single(h.Messages(h.Bob, "UPDATE "));
        Assert.Equal("90;refresher=uac", update.Headers.Get(SipHeaderNames.SessionExpires));
        Assert.Empty(h.Sent(h.Alice, "UPDATE "));
    }

    [Fact]
    public async Task PeerWithoutUpdateInAllow_IsRefreshedWithReinvite()
    {
        // RFC 4028 section 7.4: UPDATE only when the peer's Allow lists it; a re-INVITE refresh carries the unchanged offer.
        await using var h = new SessionExtensionHarness([Timers(SipSessionTimerMode.Request)], [Timers()]);
        var alice = new RecordingDescriptions("alice");
        await h.ConnectAsync(
            alice,
            new RecordingDescriptions("bob"),
            uasOptions: new SipUasOptions { Decorate = response => response.Headers.Set(SipHeaderNames.Allow, "INVITE, ACK, BYE, CANCEL, OPTIONS") });

        await h.AdvanceAsync(TimeSpan.FromSeconds(46), TimeSpan.FromSeconds(1));
        Assert.Empty(h.Sent(h.Alice, "UPDATE "));
        IReadOnlyList<SipMessage> invites = h.Messages(h.Alice, "INVITE ");
        SipMessage refresh = invites.Last();
        Assert.NotNull(refresh.To.Tag);
        Assert.False(refresh.Body.IsEmpty);
        Assert.Equal("90;refresher=uac", refresh.Headers.Get(SipHeaderNames.SessionExpires));
        Assert.Contains("offer SessionRefresh", alice.Calls);
    }

    [Fact]
    public async Task Refreshee_SendsByeBeforeExpiry_WhenNoRefreshArrives()
    {
        // RFC 4028 section 10: BYE at SE - min(32, SE/3) = 60 s for SE 90; design section 8.9 Reason.
        await using var h = new SessionExtensionHarness([Timers(SipSessionTimerMode.Request)], [Timers()]);
        (_, SipInviteSession uas) = await h.ConnectAsync(new RecordingDescriptions("alice"), new RecordingDescriptions("bob"));
        TimeSpan connected = h.Clock.Elapsed;
        h.Network.DropRule = packet => packet.Text.StartsWith("UPDATE ", StringComparison.Ordinal);

        Assert.True(await h.AdvanceUntilAsync(() => h.Sent(h.Bob, "BYE ").Count > 0, TimeSpan.FromSeconds(70), TimeSpan.FromMilliseconds(500)));
        double at = (h.Sent(h.Bob, "BYE ")[0].SentAt - connected).TotalSeconds;
        Assert.InRange(at, 59.5, 60.6);
        SipMessage bye = h.Messages(h.Bob, "BYE ")[0];
        Assert.True(bye.Headers.TryGet(SipHeaderFields.Reason, out IReadOnlyList<SipReason>? reasons));
        SipReason reason = Assert.Single(reasons);
        Assert.Equal(408, reason.Cause);
        Assert.Equal("session expired", reason.Text);
        await h.PumpUntilAsync(() => uas.State == SipInviteSessionState.Terminated);
        Assert.Equal(SipSessionEndCause.SessionExpired, uas.Termination?.Cause);
    }

    [Fact]
    public async Task RefreshBlockedByAPendingOffer_IsRetried_AndTheReinviteResetsTheTimer()
    {
        // pjua/sip_timer.c:366-392: no refresh while another offer/answer exchange is in progress; retried every second.
        await using var h = new SessionExtensionHarness([Timers(SipSessionTimerMode.Request)], [Timers()]);
        (SipInviteSession uac, _) = await h.ConnectAsync(new RecordingDescriptions("alice"), new RecordingDescriptions("bob"));
        await h.AdvanceAsync(TimeSpan.FromSeconds(40), TimeSpan.FromSeconds(1));

        bool hold = true;
        h.Network.DropRule = packet => hold && packet.From.Equals(h.Bob.EndPoint) && packet.Text.StartsWith("SIP/2.0 200", StringComparison.Ordinal) &&
                                       packet.Text.Contains(" INVITE\r\n", StringComparison.Ordinal);
        Task<SipModifyOutcome> modify = uac.ModifyAsync().AsTask();
        await h.AdvanceAsync(TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(500));
        Assert.Empty(h.Sent(h.Alice, "UPDATE "));
        Assert.False(modify.IsCompleted);

        hold = false;
        Assert.True(await h.AdvanceUntilAsync(() => modify.IsCompleted, TimeSpan.FromSeconds(5)));
        Assert.Equal(SipModifyOutcomeKind.Accepted, (await modify).Kind);
        TimeSpan reset = h.Clock.Elapsed;

        // The successful re-INVITE was a refresh: the next refresh is 45 s after it, not one second later.
        await h.AdvanceAsync(TimeSpan.FromSeconds(40), TimeSpan.FromSeconds(1));
        Assert.Empty(h.Sent(h.Alice, "UPDATE "));
        Assert.True(await h.AdvanceUntilAsync(() => h.Sent(h.Alice, "UPDATE ").Count > 0, TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(500)));
        Assert.InRange((h.Sent(h.Alice, "UPDATE ")[0].SentAt - reset).TotalSeconds, 43, 46.5);
    }

    [Fact]
    public async Task Required_RejectsAPeerWithoutTimers_With421()
    {
        await using var h = new SessionExtensionHarness([Timers(SipSessionTimerMode.Off)], [Timers(SipSessionTimerMode.Required)]);
        SipInviteSession uac = h.Alice.Call(h.Bob, new RecordingDescriptions("alice"));
        SipInviteOutcome outcome = await h.WaitAsync(uac.InviteAsync().AsTask());
        Assert.Equal(421, outcome.Response?.StatusCode);
        Assert.Contains("timer", outcome.Response!.Headers.GetAll(SipHeaderNames.Require));
    }

    [Fact]
    public async Task SupportedOnBothSides_RunsNoTimer()
    {
        // Decision 26: by default honor the peer and request nothing.
        await using var h = new SessionExtensionHarness([Timers()], [Timers()]);
        await h.ConnectAsync(new RecordingDescriptions("alice"), new RecordingDescriptions("bob"));
        SipMessage invite = h.Messages(h.Alice, "INVITE ").First();
        Assert.Contains("timer", invite.Headers.GetAll(SipHeaderNames.Supported));
        Assert.False(invite.Headers.Contains(SipHeaderNames.SessionExpires));
        Assert.False(h.Messages(h.Bob, "SIP/2.0 200").First().Headers.Contains(SipHeaderNames.SessionExpires));
        await h.AdvanceAsync(TimeSpan.FromSeconds(120), TimeSpan.FromSeconds(5));
        Assert.Empty(h.Sent(h.Alice, "UPDATE "));
        Assert.Empty(h.Sent(h.Bob, "BYE "));
    }
}
