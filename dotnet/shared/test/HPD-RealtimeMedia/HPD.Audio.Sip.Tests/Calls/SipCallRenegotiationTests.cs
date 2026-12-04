#nullable enable

using HPD.Audio.Calls;
using HPD.Audio.Rtp;
using HPD.Media.Sdes;
using HPD.Media.Sip;

namespace HPD.Audio.Sip.Tests.Calls;

/// <summary>
/// Design 3.4, 5.1, 7.1 and 12.2: a replaced media session keeps the audio endpoints, a codec change keeps the PCM format, a
/// removed audio stream ends the call, the encryption policy (keys only over TLS unless allowed, the 488 retry without
/// crypto, <c>Required</c> never retried), and SRTP audio.
/// </summary>
public sealed class SipCallRenegotiationTests
{
    [Fact]
    public async Task SessionReplacement_KeepsEndpoints_AudioAndCountersContinue()
    {
        await using CallStack a = await CallStack.StartAsync("a");
        await using CallStack b = await CallStack.StartAsync("b");
        SipAudioCall call = CallKit.Dial(a, b.Uri("peer"));
        _ = call.StartOutboundAsync(CallKit.Timeout);
        await using PeerCall peer = await PeerCall.AnswerNextAsync(b);
        await call.WaitForConnectedAsync().WithTimeout();
        await using AudioTap atCall = AudioTap.Of(call);
        IAudioSourceAndSink endpoints = new(call.InboundAudio, call.OutboundAudio);
        Assert.True(await peer.Handler.PlaysToneToAsync(atCall, 400));
        RtpAudioSession first = call.Session!;
        long before = call.Statistics.ReceivedPackets;

        // A new packet time cannot be taken in place: the media session is replaced (finding 10).
        peer.Handler.RewriteOffer = sdp => SdpEdits.WithPacketTime(sdp, 40);
        Assert.Equal(SipModifyOutcomeKind.Accepted, (await peer.Session.ModifyAsync().AsTask().WithTimeout()).Kind);
        await CallKit.EventuallyAsync(() => !ReferenceEquals(call.Session, first), "the session is replaced");
        Assert.Equal(TimeSpan.FromMilliseconds(40), call.Session!.SendPacketTime);
        Assert.Equal(endpoints, new IAudioSourceAndSink(call.InboundAudio, call.OutboundAudio));
        Assert.True(await peer.Handler.PlaysToneToAsync(atCall, 800), "Inbound audio continues on the replacement.");
        Assert.True(await CallKit.CarriesToneAsync(call, new AudioTapOf(peer.Handler.Inbound), 650), "Outbound audio continues on the replacement.");
        Assert.True(call.Statistics.ReceivedPackets > before, "The counters add up the replaced session.");
        await call.HangUpAsync();
    }

    [Fact]
    public async Task CodecChange_FromL16At16kToPcmu_KeepsThe16kEndpoints()
    {
        await using CallStack a = await CallStack.StartAsync("a");
        await using CallStack b = await CallStack.StartAsync("b");
        RtpAudioCodec[] codecs = [RtpAudioCodec.L16(16000), RtpAudioCodec.Pcmu()];
        SipAudioCall call = CallKit.Dial(a, b.Uri("peer"), CallKit.Options with { Codecs = codecs });
        _ = call.StartOutboundAsync(CallKit.Timeout);
        await using PeerCall peer = await PeerCall.AnswerNextAsync(b, new PeerHandler(new SipMediaOptions { Codecs = codecs, Inactivity = null }));
        await call.WaitForConnectedAsync().WithTimeout();
        await using AudioTap atCall = AudioTap.Of(call);
        Assert.Equal(16000, call.OutboundAudio!.PreferredFormat!.Value.SampleRate);
        Assert.True(await peer.Handler.PlaysToneToAsync(atCall, 2500), "L16 carries a 2.5 kHz tone at 16 kHz.");
        Assert.Equal(16000, atCall.LastFormat!.Value.SampleRate);

        // The peer re-offers PCMU only: a new sending codec at 8 kHz, resampled at the call's edge.
        peer.Handler.RewriteOffer = sdp => SdpEdits.WithoutPayload(sdp, 96);
        Assert.Equal(SipModifyOutcomeKind.Accepted, (await peer.Session.ModifyAsync().AsTask().WithTimeout()).Kind);
        await CallKit.EventuallyAsync(() => call.Session?.MediaMap.PrimaryFormat.EncodedFormat.SampleRate == 8000, "PCMU runs");
        Assert.True(await peer.Handler.PlaysToneToAsync(atCall, 700), "Inbound audio continues after the codec change.");
        Assert.Equal(16000, atCall.LastFormat!.Value.SampleRate);
        Assert.Equal(16000, call.OutboundAudio!.PreferredFormat!.Value.SampleRate);
        Assert.True(await CallKit.CarriesToneAsync(call, new AudioTapOf(peer.Handler.Inbound), 900), "Outbound audio is resampled to 8 kHz.");
        await call.HangUpAsync();
    }

    [Fact]
    public async Task RemovedAudioInPeerOffer_AnsweredThenByeWith488_NotAcceptable()
    {
        await using CallStack a = await CallStack.StartAsync("a");
        await using CallStack b = await CallStack.StartAsync("b");
        SipAudioCall call = CallKit.Dial(a, b.Uri("peer"));
        _ = call.StartOutboundAsync(CallKit.Timeout);
        await using PeerCall peer = await PeerCall.AnswerNextAsync(b);
        await call.WaitForConnectedAsync().WithTimeout();

        peer.Handler.RewriteOffer = SdpEdits.RemoveAudio;
        await peer.Session.ModifyAsync().AsTask().WithTimeout();
        await CallKit.ClosedAsync(call);
        Assert.Equal(AudioCallFailure.NotAcceptable, call.Failure);
        Assert.Equal(new SipReason("SIP", 488, "audio stream removed"), call.Termination!.Reason);
        Assert.Equal(SipSessionEndCause.LocalBye, call.Termination.Cause);
        Assert.Contains("m=audio 0 ", CallKit.Body(a.Sent(m => m.StartsWith("SIP/2.0 200", StringComparison.Ordinal) && CallKit.Header(m, "CSeq")!.EndsWith("INVITE", StringComparison.Ordinal)).Last()), StringComparison.Ordinal);
    }

    [Fact]
    public async Task RemovedAudioInAnswerToOurOffer_EndsNotAcceptable()
    {
        await using CallStack a = await CallStack.StartAsync("a");
        await using CallStack b = await CallStack.StartAsync("b");
        SipAudioCall call = CallKit.Dial(a, b.Uri("peer"));
        _ = call.StartOutboundAsync(CallKit.Timeout);
        await using PeerCall peer = await PeerCall.AnswerNextAsync(b);
        await call.WaitForConnectedAsync().WithTimeout();

        peer.Handler.RewriteAnswer = SdpEdits.RemoveAudio;
        AudioCallException hold = await Assert.ThrowsAsync<AudioCallException>(() => call.HoldAsync().AsTask());
        Assert.Equal(AudioCallFailure.InvalidState, hold.Reason);
        await call.WaitForEndAsync().WithTimeout();
        Assert.Equal(AudioCallFailure.NotAcceptable, call.Failure);
        Assert.Equal(SipSessionEndCause.OfferAnswerFailed, call.Termination!.Cause);
        Assert.Equal(488, call.Termination.Reason!.Cause);
    }

    [Fact]
    public async Task BestEffortSrtp_RefusedWith488_RetriedOnceWithoutCrypto()
    {
        await using CallStack a = await CallStack.StartAsync("a");
        await using CallStack b = await CallStack.StartAsync("b");
        SipAudioCall call = CallKit.Dial(a, b.Uri("plain"), CallKit.Options with { Encryption = SipMediaEncryption.BestEffort, AllowKeysOverInsecureSignaling = true });
        _ = call.StartOutboundAsync(CallKit.Timeout);

        // A stock FreeSWITCH refuses RTP/AVP with a=crypto.
        SipIncomingInvite first = await b.NextInviteAsync();
        Assert.Contains("a=crypto:", first.Request.GetBody()!.GetText(), StringComparison.Ordinal);
        Assert.Contains("RTP/AVP ", first.Request.GetBody()!.GetText(), StringComparison.Ordinal);
        await first.RejectAsync(488);

        var handler = new PeerHandler();
        await using PeerCall peer = await PeerCall.AnswerNextAsync(b, handler);
        await call.WaitForConnectedAsync().WithTimeout();
        string retried = handler.OffersReceived.Single().Sdp;
        Assert.DoesNotContain("a=crypto:", retried, StringComparison.Ordinal);
        Assert.Equal(first.Request.CallId, peer.Session.CallId);
        await using AudioTap atCall = AudioTap.Of(call);
        Assert.True(await handler.PlaysToneToAsync(atCall, 560));
        await call.HangUpAsync();
    }

    [Fact]
    public async Task RequiredSrtp_RefusedWith488_NotRetried_NotAcceptable()
    {
        await using CallStack a = await CallStack.StartAsync("a");
        await using CallStack b = await CallStack.StartAsync("b");
        SipAudioCall call = CallKit.Dial(a, b.Uri("plain"), CallKit.Options with { Encryption = SipMediaEncryption.Required, AllowKeysOverInsecureSignaling = true });
        _ = call.StartOutboundAsync(CallKit.Timeout);
        SipIncomingInvite first = await b.NextInviteAsync();
        Assert.Contains("RTP/SAVP ", first.Request.GetBody()!.GetText(), StringComparison.Ordinal);
        await first.RejectAsync(488);

        await call.WaitForEndAsync().WithTimeout();
        Assert.Equal(AudioCallFailure.NotAcceptable, call.Failure);
        await Assert.ThrowsAsync<OperationCanceledException>(() => b.NextInviteAsync(TimeSpan.FromMilliseconds(500)));
    }

    [Fact]
    public async Task EncryptionPolicy_KeysOnlyOverTls()
    {
        await using CallStack a = await CallStack.StartAsync("a");
        await using CallStack b = await CallStack.StartAsync("b");

        // Required over UDP without the opt-in fails before anything is sent.
        SipAudioCallOptions required = CallKit.Options with { Encryption = SipMediaEncryption.Required };
        AudioCallException refused = Assert.Throws<AudioCallException>(() => CallKit.Dial(a, b.Uri("x"), required));
        Assert.Equal(AudioCallFailure.NotAcceptable, refused.Reason);
        Assert.Empty(a.Sent(m => CallKit.IsRequest(m, "INVITE")));

        // Best effort over UDP offers plain RTP.
        SipAudioCall call = CallKit.Dial(a, b.Uri("x"), CallKit.Options with { Encryption = SipMediaEncryption.BestEffort });
        _ = call.StartOutboundAsync(CallKit.Timeout);
        SipIncomingInvite invite = await b.NextInviteAsync();
        Assert.DoesNotContain("a=crypto:", invite.Request.GetBody()!.GetText(), StringComparison.Ordinal);

        // An incoming RTP/AVP offer with keys over UDP is answered without them.
        SipAudioCall incoming = CallKit.Incoming(invite, CallKit.Options with { Encryption = SipMediaEncryption.BestEffort });
        await incoming.AnswerAsync();
        await call.WaitForConnectedAsync().WithTimeout();
        // The 200 is retransmitted until the ACK arrives (RFC 3261 section 13.3.1.4); every copy carries the same body.
        Assert.DoesNotContain("a=crypto:", CallKit.Body(b.Sent(m => CallKit.IsResponse(m, 200, "INVITE")).First()), StringComparison.Ordinal);
        await call.HangUpAsync();
        await incoming.WaitForEndAsync().WithTimeout();
    }

    [Fact]
    public async Task SrtpCall_WithKeysAllowed_CarriesAudioBothWays()
    {
        await using CallStack a = await CallStack.StartAsync("a");
        await using CallStack b = await CallStack.StartAsync("b");
        SipAudioCallOptions srtp = CallKit.Options with { Encryption = SipMediaEncryption.Required, AllowKeysOverInsecureSignaling = true };
        (SipAudioCall outgoing, SipAudioCall incoming) = await CallKit.ConnectAsync(a, b, srtp, srtp);
        await using AudioTap atA = AudioTap.Of(outgoing);
        await using AudioTap atB = AudioTap.Of(incoming);
        // Over UDP the INVITE is retransmitted until a response arrives (RFC 3261 section 17.1.1.2); every copy is the same.
        Assert.Contains("RTP/SAVP", CallKit.Body(a.Sent(m => CallKit.IsRequest(m, "INVITE")).First()), StringComparison.Ordinal);
        Assert.True(await CallKit.CarriesToneAsync(outgoing, atB, 440));
        Assert.True(await CallKit.CarriesToneAsync(incoming, atA, 880));
        await outgoing.HangUpAsync();
    }

    [Fact]
    public async Task IncomingOffer_RequiredButInsecure_RefusedWith488()
    {
        await using CallStack a = await CallStack.StartAsync("a");
        await using CallStack b = await CallStack.StartAsync("b");
        SipAudioCall call = CallKit.Dial(a, b.Uri("x"));
        _ = call.StartOutboundAsync(CallKit.Timeout);
        SipIncomingInvite invite = await b.NextInviteAsync();
        SipAudioCallOptions required = CallKit.Options with { Encryption = SipMediaEncryption.Required };
        Assert.Equal(488, (await SipAudioCall.CheckOfferAsync(invite, required))!.Value.Status);
        Assert.Null(await SipAudioCall.CheckOfferAsync(invite, CallKit.Options));

        SipAudioCall incoming = CallKit.Incoming(invite, required);
        AudioCallException refused = await Assert.ThrowsAsync<AudioCallException>(() => incoming.AnswerAsync().AsTask());
        Assert.Equal(AudioCallFailure.NotAcceptable, refused.Reason);
        await call.WaitForEndAsync().WithTimeout();
        Assert.Equal(AudioCallFailure.NotAcceptable, call.Failure);
        Assert.Equal(488, call.Termination!.StatusCode);
        await incoming.WaitForEndAsync().WithTimeout();
        Assert.Equal(AudioCallFailure.NotAcceptable, incoming.Failure);
    }

    private readonly record struct IAudioSourceAndSink(object? Source, object? Sink);
}
