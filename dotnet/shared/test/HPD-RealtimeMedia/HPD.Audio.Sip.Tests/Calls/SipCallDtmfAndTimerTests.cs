#nullable enable

using System.Text;
using HPD.Audio.Calls;
using HPD.Media.Sdes;
using HPD.Media.Sip;

namespace HPD.Audio.Sip.Tests.Calls;

/// <summary>
/// Design 7.3, 7.4, 5.1 and 12.2: SIP INFO DTMF (both body types, deduplicated against RFC 4733), the media timeout (BYE
/// <c>Q.850;cause=102</c>, suspended on hold), and the <c>KeyExpired</c> rekey re-INVITE.
/// </summary>
public sealed class SipCallDtmfAndTimerTests
{
    [Fact]
    public async Task InfoDtmf_BothBodyTypes_PublishedAsSipInfo()
    {
        await using CallStack a = await CallStack.StartAsync("a");
        await using CallStack b = await CallStack.StartAsync("b");
        (SipAudioCall near, SipAudioCall far) = await CallKit.ConnectAsync(a, b);
        Task<List<DtmfEvent>> reading = CallKit.ReadDigitsAsync(near, 3, TimeSpan.FromSeconds(10));
        await Task.Delay(100);

        SipResponse relay = await far.SipSession.SendRequestAsync(SipMethod.Info, Body("application/dtmf-relay", "Signal=5\r\nDuration=160\r\n"));
        SipResponse dtmf = await far.SipSession.SendRequestAsync(SipMethod.Info, Body("application/dtmf", "#"));
        SipResponse code = await far.SipSession.SendRequestAsync(SipMethod.Info, Body("application/dtmf-relay", "Signal= 10\r\nDuration= 250\r\n"));
        Assert.Equal(200, relay.StatusCode);
        Assert.Equal(200, dtmf.StatusCode);
        Assert.Equal(200, code.StatusCode);

        List<DtmfEvent> digits = await reading;
        Assert.Equal([DtmfDigit.Five, DtmfDigit.Pound, DtmfDigit.Star], digits.Select(d => d.Digit));
        Assert.All(digits, d => Assert.Equal(DtmfSource.SipInfo, d.Source));
        Assert.Equal(TimeSpan.FromMilliseconds(160), digits[0].Duration);
        Assert.Null(digits[1].Duration);
        Assert.Contains(a.Sent(m => CallKit.IsRequest(m, "INVITE")), invite => CallKit.Header(invite, "Allow")?.Contains("INFO", StringComparison.Ordinal) == true);
        Assert.Contains(b.Sent(m => CallKit.IsResponse(m, 200, "INVITE")), ok => CallKit.Header(ok, "Allow")?.Contains("INFO", StringComparison.Ordinal) == true);
        await near.HangUpAsync();
    }

    [Fact]
    public async Task InfoDtmf_SameDigitAsRfc4733_DeliveredOnce()
    {
        await using CallStack a = await CallStack.StartAsync("a");
        await using CallStack b = await CallStack.StartAsync("b");
        (SipAudioCall near, SipAudioCall far) = await CallKit.ConnectAsync(a, b);
        Task<List<DtmfEvent>> reading = CallKit.ReadDigitsAsync(near, 3, TimeSpan.FromSeconds(4));
        await Task.Delay(100);

        // The peer sends 7 both ways at once (RFC 4733 events and INFO), then 8 only as an event, then 9 only as INFO.
        Task events = far.SendDtmfAsync("7").AsTask();
        await far.SipSession.SendRequestAsync(SipMethod.Info, Body("application/dtmf-relay", "Signal=7\r\nDuration=100\r\n"));
        await events;
        await Task.Delay(400);
        await far.SendDtmfAsync("8");
        await Task.Delay(400);
        await far.SipSession.SendRequestAsync(SipMethod.Info, Body("application/dtmf-relay", "Signal=9\r\nDuration=100\r\n"));

        List<DtmfEvent> digits = await reading;
        Assert.Equal([DtmfDigit.Seven, DtmfDigit.Eight, DtmfDigit.Nine], digits.Select(d => d.Digit));
        Assert.Equal(DtmfSource.Rfc4733, digits[1].Source);
        Assert.Equal(DtmfSource.SipInfo, digits[2].Source);
        await near.HangUpAsync();
    }

    [Fact]
    public async Task Info_UnknownTypeIs415_BadBodyIs400_EmptyIs200_DisabledIs405()
    {
        await using CallStack a = await CallStack.StartAsync("a");
        await using CallStack b = await CallStack.StartAsync("b");
        (SipAudioCall near, SipAudioCall far) = await CallKit.ConnectAsync(a, b);

        SipResponse unknown = await far.SipSession.SendRequestAsync(SipMethod.Info, Body("text/plain", "hello"));
        Assert.Equal(415, unknown.StatusCode);
        Assert.Contains("application/dtmf-relay", unknown.Headers.Get(SipHeaderNames.Accept), StringComparison.Ordinal);
        Assert.Equal(400, (await far.SipSession.SendRequestAsync(SipMethod.Info, Body("application/dtmf-relay", "Signal=Z\r\n"))).StatusCode);
        Assert.Equal(200, (await far.SipSession.SendRequestAsync(SipMethod.Info)).StatusCode);
        await near.HangUpAsync();

        (SipAudioCall quiet, SipAudioCall other) = await CallKit.ConnectAsync(a, b, CallKit.Options with { ReceiveInfoDtmf = false });
        Assert.Equal(405, (await other.SipSession.SendRequestAsync(SipMethod.Info, Body("application/dtmf", "1"))).StatusCode);
        await quiet.HangUpAsync();
    }

    [Fact]
    public async Task MediaTimeout_EndsWithByeCause102()
    {
        await using CallStack a = await CallStack.StartAsync("a");
        await using CallStack b = await CallStack.StartAsync("b");
        SipAudioCallOptions watched = CallKit.Options with { Inactivity = new HPD.Audio.Rtp.RtpInactivityOptions { Initial = TimeSpan.FromSeconds(1), Ongoing = TimeSpan.FromSeconds(1) } };
        SipAudioCallOptions silent = CallKit.Options with { IdleFill = HPD.Audio.Rtp.RtpIdleFill.None };
        (SipAudioCall near, SipAudioCall far) = await CallKit.ConnectAsync(a, b, watched, silent);

        await near.WaitForEndAsync().WithTimeout(TimeSpan.FromSeconds(10));
        Assert.Equal(AudioCallFailure.MediaTimeout, near.Failure);
        Assert.Equal(AudioCallEnd.Failed, near.End);
        await far.WaitForEndAsync().WithTimeout();
        Assert.Equal(new SipReason("Q.850", 102, "media timeout"), far.Termination!.Reason);
    }

    [Fact]
    public async Task MediaTimeout_SuspendedWhileRemoteHolds_RestartsOnResume()
    {
        await using CallStack a = await CallStack.StartAsync("a");
        await using CallStack b = await CallStack.StartAsync("b");
        SipAudioCallOptions watched = CallKit.Options with { Inactivity = new HPD.Audio.Rtp.RtpInactivityOptions { Initial = TimeSpan.FromSeconds(2), Ongoing = TimeSpan.FromSeconds(2) } };
        SipAudioCallOptions silent = CallKit.Options with { IdleFill = HPD.Audio.Rtp.RtpIdleFill.None };
        (SipAudioCall near, SipAudioCall far) = await CallKit.ConnectAsync(a, b, watched, silent);

        // The far end holds right away and sends nothing: no timeout while it holds.
        await far.HoldAsync();
        await CallKit.EventuallyAsync(() => near.IsRemoteHold, "remote hold");
        await Task.Delay(TimeSpan.FromSeconds(4));
        Assert.Equal(AudioCallState.Connected, near.State);

        await far.ResumeAsync();
        await near.WaitForEndAsync().WithTimeout(TimeSpan.FromSeconds(10));
        Assert.Equal(AudioCallFailure.MediaTimeout, near.Failure);
    }

    [Fact]
    public async Task KeyExpired_RenewsKeysAndReinvites()
    {
        await using CallStack a = await CallStack.StartAsync("a");
        await using CallStack b = await CallStack.StartAsync("b");
        SipAudioCallOptions srtp = CallKit.Options with { Encryption = SipMediaEncryption.BestEffort, AllowKeysOverInsecureSignaling = true };
        SipAudioCall near = CallKit.Dial(a, b.Uri("peer"), srtp);
        _ = near.StartOutboundAsync(CallKit.Timeout);

        // The peer's first answer gives its key a lifetime of 2^6 packets (RFC 4568 section 6.1): about 1.3 s of audio.
        var handler = new PeerHandler(new SipMediaOptions { Sdes = SdesMode.BestEffort, Inactivity = null });
        int answers = 0;
        handler.RewriteAnswer = sdp => Interlocked.Increment(ref answers) == 1 ? SdpEdits.WithKeyLifetime(sdp, 6) : sdp;
        await using PeerCall peer = await PeerCall.AnswerNextAsync(b, handler);
        await near.WaitForConnectedAsync().WithTimeout();
        await using AudioTap atNear = AudioTap.Of(near);
        using var stop = new CancellationTokenSource();
        Task tone = handler.SendToneAsync(300, TimeSpan.FromSeconds(30), stop.Token);

        await CallKit.EventuallyAsync(() => handler.OffersReceived.Count >= 2, "the rekey re-INVITE", TimeSpan.FromSeconds(10));
        (SipOfferKind kind, string reoffer) = handler.OffersReceived.ToArray()[1];
        Assert.Equal(SipOfferKind.Reinvite, kind);
        string initial = handler.OffersReceived.First().Sdp;
        Assert.NotEmpty(SdpEdits.InlineKeys(reoffer));
        Assert.Empty(SdpEdits.InlineKeys(initial).Intersect(SdpEdits.InlineKeys(reoffer)));
        Assert.True(await atNear.WaitForToneAsync(300, TimeSpan.FromSeconds(5)), "Audio flows on the renewed keys.");
        Assert.Equal(AudioCallState.Connected, near.State);
        await stop.CancelAsync();
        await tone;
        await near.HangUpAsync();
    }

    private static SipBody Body(string type, string text) => new(type, Encoding.UTF8.GetBytes(text));
}
