#nullable enable

using HPD.Media.Sip.Tests.Dialogs;

namespace HPD.Media.Sip.Tests.Sessions;

/// <summary>
/// RFC 4028 negotiation without timers: the user agent server table (section 9, table 2), 422 and 421, Min-SE memory
/// (section 7.4), the user agent client's processing of 2xx and 422 (sections 7.2 and 7.3), and the refresh timing
/// (section 10). Design section 8.9 and the "RFC 4028 negotiation table" of 13.3.
/// </summary>
public sealed class SipSessionTimerNegotiationTests
{
    [Fact]
    public void Options_Validate()
    {
        new SipSessionTimerOptions().Validate();
        Assert.Throws<ArgumentException>(() => new SipSessionTimerOptions { MinSE = TimeSpan.FromSeconds(89) }.Validate());
        Assert.Throws<ArgumentException>(() => new SipSessionTimerOptions { MinSE = TimeSpan.FromSeconds(90.5) }.Validate());
        Assert.Throws<ArgumentException>(() => new SipSessionTimerOptions { SessionExpires = TimeSpan.FromSeconds(100), MinSE = TimeSpan.FromSeconds(120) }.Validate());
        Assert.Throws<ArgumentException>(() => new SipSessionTimerOptions { BlockedRefreshRetryDelay = TimeSpan.Zero }.Validate());
    }

    // RFC 4028 section 9, table 2, plus our local policy columns.
    [Theory]
    // supported, Session-Expires, mode, expected status, interval, refresher, Require: timer
    [InlineData(false, null, SipSessionTimerMode.Supported, 0, 0u, null, false)]
    [InlineData(true, null, SipSessionTimerMode.Supported, 0, 0u, null, false)]
    [InlineData(false, "1800", SipSessionTimerMode.Supported, 0, 1800u, SipSessionRefresher.Uas, false)]           // N/none -> uas
    [InlineData(false, "1800;refresher=uac", SipSessionTimerMode.Supported, 0, 1800u, SipSessionRefresher.Uas, false)] // N/uac (NA) -> uas
    [InlineData(true, "1800", SipSessionTimerMode.Supported, 0, 1800u, SipSessionRefresher.Uac, true)]               // Y/none -> preferred (uac)
    [InlineData(true, "1800;refresher=uac", SipSessionTimerMode.Supported, 0, 1800u, SipSessionRefresher.Uac, true)]
    [InlineData(true, "1800;refresher=uas", SipSessionTimerMode.Supported, 0, 1800u, SipSessionRefresher.Uas, true)]
    [InlineData(true, "60", SipSessionTimerMode.Supported, 422, 0u, null, false)]                                    // below 90: 422
    [InlineData(false, "60", SipSessionTimerMode.Supported, 0, 90u, SipSessionRefresher.Uas, false)]                 // peer cannot take 422
    [InlineData(true, null, SipSessionTimerMode.Request, 0, 1800u, SipSessionRefresher.Uac, true)]
    [InlineData(false, null, SipSessionTimerMode.Request, 0, 1800u, SipSessionRefresher.Uas, false)]
    [InlineData(true, "3600", SipSessionTimerMode.Request, 0, 1800u, SipSessionRefresher.Uac, true)]                // reduced to ours
    [InlineData(true, "3600", SipSessionTimerMode.Supported, 0, 3600u, SipSessionRefresher.Uac, true)]              // honored
    [InlineData(false, null, SipSessionTimerMode.Required, 421, 0u, null, false)]
    [InlineData(false, "1800", SipSessionTimerMode.Off, 0, 0u, null, false)]
    public void Uas_NegotiationTable(bool supported, string? sessionExpires, SipSessionTimerMode mode, int status, uint interval, SipSessionRefresher? refresher, bool require)
    {
        var negotiator = new SipSessionTimerNegotiator(new SipSessionTimerOptions { Mode = mode });
        SipRequest invite = Invite(supported ? "Supported: timer" : null, sessionExpires is null ? null : "Session-Expires: " + sessionExpires);

        SipSessionTimerUasDecision decision = negotiator.EvaluateRequest(invite);

        Assert.Equal(status, decision.Status);
        Assert.Equal(interval, decision.Interval);
        if (refresher is { } expected)
        {
            Assert.Equal(expected, decision.Refresher);
        }

        Assert.Equal(require, decision.RequireTimer);
    }

    [Fact]
    public void Uas_422_CarriesTheLargerMinSE_AndTheRetryIsAccepted()
    {
        // RFC 4028 section 9: 422 with Min-SE; the threshold also honors the request's Min-SE (pjua/sip_timer.c:1083-1093).
        var negotiator = new SipSessionTimerNegotiator(new SipSessionTimerOptions { MinSE = TimeSpan.FromSeconds(300), SessionExpires = TimeSpan.FromSeconds(600) });
        SipSessionTimerUasDecision decision = negotiator.EvaluateRequest(Invite("Supported: timer", "Session-Expires: 120", "Min-SE: 120"));
        Assert.Equal(422, decision.Status);
        Assert.Equal(300u, decision.MinSE);

        SipResponse response = SipResponse.Create(Invite("Supported: timer"), 422);
        negotiator.DecorateResponse(response, decision);
        Assert.Equal("300", response.Headers.Get(SipHeaderNames.MinSE));

        decision = negotiator.EvaluateRequest(Invite("Supported: timer", "Session-Expires: 300", "Min-SE: 300"));
        Assert.Equal(0, decision.Status);
        Assert.Equal(300u, decision.Interval);
    }

    [Fact]
    public void Uas_RejectsMalformedHeadersWith400()
    {
        var negotiator = new SipSessionTimerNegotiator(new SipSessionTimerOptions());
        Assert.Equal(400, negotiator.EvaluateRequest(Invite("Supported: timer", "Session-Expires: soon")).Status);
        Assert.Equal(400, negotiator.EvaluateRequest(Invite("Supported: timer", "Session-Expires: 1800;refresher=both")).Status);
        Assert.Equal(400, negotiator.EvaluateRequest(Invite("Supported: timer", "Session-Expires: 1800", "Min-SE: x")).Status);
    }

    [Fact]
    public void Uas_2xxCarriesSessionExpiresAndRequire_AndStartsTheTimer()
    {
        var negotiator = new SipSessionTimerNegotiator(new SipSessionTimerOptions());
        SipRequest invite = Invite("Supported: timer", "Session-Expires: 1200;refresher=uas");
        SipSessionTimerUasDecision decision = negotiator.EvaluateRequest(invite);
        SipResponse ok = SipResponse.Create(invite, 200);
        negotiator.DecorateResponse(ok, decision);

        Assert.Equal("1200;refresher=uas", ok.Headers.Get(SipHeaderNames.SessionExpires));
        Assert.Equal("timer", ok.Headers.Get(SipHeaderNames.Require));
        Assert.True(negotiator.ApplySentResponse(decision));
        Assert.True(negotiator.IsLocalRefresher);
        Assert.Equal(TimeSpan.FromSeconds(600), negotiator.RefreshDelay);
        Assert.Equal(TimeSpan.FromSeconds(1200), negotiator.ExpirationDelay);
    }

    [Fact]
    public void Uas_KeepsTheRefresherOnARefreshWithoutOne()
    {
        // pjua/sip_timer.c:1131-1146: an established refresher is kept when the refresh names none.
        var negotiator = new SipSessionTimerNegotiator(new SipSessionTimerOptions { PreferredRefresher = SipSessionRefresher.Uas });
        SipSessionTimerUasDecision first = negotiator.EvaluateRequest(Invite("Supported: timer", "Session-Expires: 1800"));
        Assert.Equal(SipSessionRefresher.Uas, first.Refresher);
        negotiator.ApplySentResponse(first);
        Assert.True(negotiator.IsLocalRefresher);

        // The peer re-INVITEs without a refresher: the local side (now still UAS) keeps refreshing.
        SipSessionTimerUasDecision refresh = negotiator.EvaluateRequest(Invite("Supported: timer", "Session-Expires: 1800"));
        Assert.Equal(SipSessionRefresher.Uas, refresh.Refresher);
    }

    [Fact]
    public void Uas_2xxWithoutTimerTurnsItOff()
    {
        var negotiator = new SipSessionTimerNegotiator(new SipSessionTimerOptions());
        negotiator.ApplySentResponse(negotiator.EvaluateRequest(Invite("Supported: timer", "Session-Expires: 1800")));
        Assert.True(negotiator.Active);
        SipSessionTimerUasDecision none = negotiator.EvaluateRequest(Invite("Supported: timer"));
        SipResponse ok = SipResponse.Create(Invite(), 200);
        negotiator.DecorateResponse(ok, none);
        Assert.False(ok.Headers.Contains(SipHeaderNames.SessionExpires));
        Assert.False(negotiator.ApplySentResponse(none));
    }

    [Theory]
    [InlineData(SipSessionTimerMode.Off, false, false, false)]
    [InlineData(SipSessionTimerMode.Supported, true, false, false)]
    [InlineData(SipSessionTimerMode.Request, true, false, true)]
    [InlineData(SipSessionTimerMode.Required, true, true, true)]
    public void Uac_InitialInviteHeadersPerMode(SipSessionTimerMode mode, bool supported, bool require, bool sessionExpires)
    {
        var negotiator = new SipSessionTimerNegotiator(new SipSessionTimerOptions { Mode = mode });
        SipRequest invite = DialogMessages.OutgoingInvite();
        negotiator.DecorateRequest(invite);

        Assert.Equal(supported, invite.Headers.GetAll(SipHeaderNames.Supported).Contains("timer"));
        Assert.Equal(require, invite.Headers.GetAll(SipHeaderNames.Require).Contains("timer"));
        Assert.Equal(sessionExpires ? "1800" : null, invite.Headers.Get(SipHeaderNames.SessionExpires));
        Assert.Equal(sessionExpires ? "90" : null, invite.Headers.Get(SipHeaderNames.MinSE));
    }

    [Fact]
    public void Uac_2xxDecidesTheRefresher()
    {
        var negotiator = new SipSessionTimerNegotiator(new SipSessionTimerOptions { Mode = SipSessionTimerMode.Request });
        SipRequest invite = DialogMessages.OutgoingInvite();
        negotiator.DecorateRequest(invite);

        Assert.Equal(SipSessionTimerUacAction.Started, negotiator.OnResponse(invite, Ok(invite, "Session-Expires: 900;refresher=uas\nRequire: timer")));
        Assert.Equal(900u, negotiator.Interval);
        Assert.False(negotiator.IsLocalRefresher);
        Assert.Equal(TimeSpan.FromSeconds(900 - 32), negotiator.RefresheeDelay);
        Assert.True(negotiator.PeerSupportsTimer);

        // Refreshes keep the roles: refresher=uas from the local side (RFC 4028 section 7.4).
        SipRequest update = DialogMessages.OutgoingInvite();
        negotiator.DecorateRequest(update);
        Assert.Equal("900;refresher=uas", update.Headers.Get(SipHeaderNames.SessionExpires));

        Assert.Equal(SipSessionTimerUacAction.Started, negotiator.OnResponse(invite, Ok(invite, "Session-Expires: 900")));
        Assert.True(negotiator.IsLocalRefresher);   // absent refresher: uac (pjua/sip_timer.c:948-960)
    }

    [Fact]
    public void Uac_2xxWithoutSessionExpires_TurnsTheTimerOff_UnlessRequired()
    {
        // RFC 4028 section 7.2 and design section 8.9.
        var request = new SipSessionTimerNegotiator(new SipSessionTimerOptions { Mode = SipSessionTimerMode.Request });
        SipRequest invite = DialogMessages.OutgoingInvite();
        request.DecorateRequest(invite);
        Assert.Equal(SipSessionTimerUacAction.None, request.OnResponse(invite, Ok(invite, string.Empty)));
        Assert.False(request.Active);

        var required = new SipSessionTimerNegotiator(new SipSessionTimerOptions { Mode = SipSessionTimerMode.Required, SessionExpires = TimeSpan.FromSeconds(600) });
        SipRequest invite2 = DialogMessages.OutgoingInvite();
        required.DecorateRequest(invite2);
        Assert.Equal(SipSessionTimerUacAction.Started, required.OnResponse(invite2, Ok(invite2, string.Empty)));
        Assert.True(required.IsLocalRefresher);
        Assert.Equal(600u, required.Interval);

        var supported = new SipSessionTimerNegotiator(new SipSessionTimerOptions());
        supported.OnResponse(invite, Ok(invite, "Session-Expires: 1800;refresher=uac"));
        Assert.True(supported.Active);
        Assert.Equal(SipSessionTimerUacAction.Stopped, supported.OnResponse(invite, Ok(invite, string.Empty)));
    }

    [Fact]
    public void Uac_422RaisesSessionExpiresOnce()
    {
        // RFC 4028 sections 7.3 and 7.4; pjua/sip_timer.c:772-831.
        var negotiator = new SipSessionTimerNegotiator(new SipSessionTimerOptions { Mode = SipSessionTimerMode.Request, SessionExpires = TimeSpan.FromSeconds(120) });
        SipRequest invite = DialogMessages.OutgoingInvite(cseq: 10);
        negotiator.DecorateRequest(invite);
        Assert.Equal("120", invite.Headers.Get(SipHeaderNames.SessionExpires));

        Assert.Equal(SipSessionTimerUacAction.Retry, negotiator.OnResponse(invite, Response(invite, 422, "Min-SE: 600")));
        SipRequest retry = DialogMessages.OutgoingInvite(cseq: 11);
        negotiator.DecorateRequest(retry);
        Assert.Equal("600", retry.Headers.Get(SipHeaderNames.SessionExpires));
        Assert.Equal("600", retry.Headers.Get(SipHeaderNames.MinSE));

        // A second 422 to the retry ends the loop.
        Assert.Equal(SipSessionTimerUacAction.Failed, negotiator.OnResponse(retry, Response(retry, 422, "Min-SE: 900")));
        Assert.Equal(SipSessionTimerUacAction.Failed, new SipSessionTimerNegotiator(new SipSessionTimerOptions()).OnResponse(invite, Response(invite, 422, string.Empty)));
    }

    [Fact]
    public void Uac_After422InSupportedMode_SendsMinSEOnly()
    {
        // RFC 4028 section 7.4: Min-SE MUST follow a 422 even when the local side requests no timer (a proxy asked).
        var negotiator = new SipSessionTimerNegotiator(new SipSessionTimerOptions());
        SipRequest invite = DialogMessages.OutgoingInvite(cseq: 1);
        negotiator.DecorateRequest(invite);
        Assert.Null(invite.Headers.Get(SipHeaderNames.MinSE));
        Assert.Equal(SipSessionTimerUacAction.Retry, negotiator.OnResponse(invite, Response(invite, 422, "Min-SE: 1000")));
        SipRequest retry = DialogMessages.OutgoingInvite(cseq: 2);
        negotiator.DecorateRequest(retry);
        Assert.Equal("1000", retry.Headers.Get(SipHeaderNames.MinSE));
        Assert.Null(retry.Headers.Get(SipHeaderNames.SessionExpires));
    }

    [Fact]
    public void ReceivedMinSE_IsRememberedForOwnRefreshes()
    {
        var negotiator = new SipSessionTimerNegotiator(new SipSessionTimerOptions());
        negotiator.ApplySentResponse(negotiator.EvaluateRequest(Invite("Supported: timer", "Session-Expires: 1800", "Min-SE: 400")));
        SipRequest refresh = DialogMessages.OutgoingInvite();
        negotiator.DecorateRequest(refresh);
        Assert.Equal("400", refresh.Headers.Get(SipHeaderNames.MinSE));
        Assert.Equal("1800;refresher=uas", refresh.Headers.Get(SipHeaderNames.SessionExpires));
    }

    [Theory]
    [InlineData(90u, 60)]       // min(32, 30) = 30
    [InlineData(1800u, 1768)]   // min(32, 600) = 32
    [InlineData(96u, 64)]
    public void RefresheeDelay_IsIntervalMinusMin32AndAThird(uint interval, int expected)
    {
        // RFC 4028 section 10; pjua/sip_timer.c:476-484.
        var negotiator = new SipSessionTimerNegotiator(new SipSessionTimerOptions());
        negotiator.ApplySentResponse(new SipSessionTimerUasDecision(0, interval, SipSessionRefresher.Uac, true, 0));
        Assert.Equal(TimeSpan.FromSeconds(expected), negotiator.RefresheeDelay);
    }

    [Fact]
    public void ObservePeer_TracksUpdateInAllow()
    {
        var negotiator = new SipSessionTimerNegotiator(new SipSessionTimerOptions());
        negotiator.ObservePeer(Invite("Allow: INVITE, ACK, BYE, UPDATE"));
        Assert.True(negotiator.RefreshWithUpdate);
        negotiator.PreferReinvite = true;
        Assert.False(negotiator.RefreshWithUpdate);
        negotiator.ObservePeer(Invite("Allow: INVITE, ACK, BYE"));
        Assert.False(negotiator.PeerAllowsUpdate);
    }

    [Fact]
    public void Off_AddsNothing()
    {
        var negotiator = new SipSessionTimerNegotiator(new SipSessionTimerOptions { Mode = SipSessionTimerMode.Off });
        SipRequest invite = DialogMessages.OutgoingInvite();
        negotiator.DecorateRequest(invite);
        Assert.False(invite.Headers.Contains(SipHeaderNames.Supported));
        Assert.Equal(SipSessionTimerUacAction.None, negotiator.OnResponse(invite, Response(invite, 422, "Min-SE: 100")));
    }

    internal static SipRequest Invite(params string?[] extra)
    {
        string lines = string.Concat(extra.Where(static line => line is not null).Select(static line => line + "\n"));
        return DialogMessages.ParseRequest(
            "INVITE sip:bob@biloxi.com SIP/2.0\n" +
            "Via: SIP/2.0/UDP pc33.atlanta.com;branch=z9hG4bK776asdhds\n" +
            "Max-Forwards: 70\nTo: <sip:bob@biloxi.com>\nFrom: <sip:alice@atlanta.com>;tag=1\n" +
            "Call-ID: c1@atlanta.com\nCSeq: 1 INVITE\nContact: <sip:alice@pc33.atlanta.com>\n" + lines +
            "Content-Length: 0\n\n");
    }

    private static SipResponse Ok(SipRequest invite, string extra) => Response(invite, 200, extra);

    private static SipResponse Response(SipRequest invite, int status, string extra) =>
        SipReliableProvisionalsTests.Response(invite, status, "peer", extra);
}
