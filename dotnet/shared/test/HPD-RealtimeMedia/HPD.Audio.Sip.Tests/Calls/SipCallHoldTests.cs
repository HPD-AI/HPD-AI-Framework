#nullable enable

using HPD.Audio.Calls;
using HPD.Audio.Primitives;
using HPD.Media.Sip;

namespace HPD.Audio.Sip.Tests.Calls;

/// <summary>
/// Design 5.2 and 12.2: hold and resume both ways in every style (<c>sendonly</c>, <c>inactive</c>, <c>c=0.0.0.0</c>), remote
/// hold reported, outbound audio stopped while held, audio both ways after resume, and a refused hold that leaves the call as
/// it was.
/// </summary>
public sealed class SipCallHoldTests
{
    [Theory]
    [InlineData(SipHoldStyle.SendOnly, "a=sendonly")]
    [InlineData(SipHoldStyle.Inactive, "a=inactive")]
    [InlineData(SipHoldStyle.LegacyZeroAddress, "a=sendonly")]
    public async Task HoldAndResume_EachStyle_PeerSeesRemoteHold_AudioStopsAndResumes(SipHoldStyle style, string direction)
    {
        await using CallStack a = await CallStack.StartAsync("a");
        await using CallStack b = await CallStack.StartAsync("b");
        (SipAudioCall holder, SipAudioCall held) = await CallKit.ConnectAsync(a, b, CallKit.Options with { HoldStyle = style });
        await using AudioTap atHolder = AudioTap.Of(holder);
        await using AudioTap atHeld = AudioTap.Of(held);
        var changes = new List<SipHoldState>();
        Task watching = Task.Run(async () =>
        {
            await foreach (SipHoldState state in held.ReadHoldChangesAsync())
            {
                lock (changes)
                {
                    changes.Add(state);
                }
            }
        });

        await holder.HoldAsync();
        Assert.True(holder.IsOnHold);
        Assert.False(holder.IsRemoteHold);
        await CallKit.EventuallyAsync(() => held.IsRemoteHold, "the held side sees remote hold");
        Assert.False(held.IsOnHold);
        string reinvite = a.Sent(m => CallKit.IsRequest(m, "INVITE")).Last();
        Assert.Contains(direction, CallKit.Body(reinvite), StringComparison.Ordinal);
        Assert.Equal(style == SipHoldStyle.LegacyZeroAddress, CallKit.Body(reinvite).Contains("c=IN IP4 0.0.0.0", StringComparison.Ordinal));

        // While held, the holder's application audio is not sent.
        Assert.False(await CallKit.HearsAnyToneAsync(holder, atHeld, 700, TimeSpan.FromSeconds(1.5)), "Held audio must not reach the peer.");

        await holder.ResumeAsync();
        Assert.False(holder.IsOnHold);
        await CallKit.EventuallyAsync(() => !held.IsRemoteHold, "the remote hold ends");
        Assert.True(await CallKit.CarriesToneAsync(holder, atHeld, 700), "Audio flows again after resume.");
        Assert.True(await CallKit.CarriesToneAsync(held, atHolder, 900), "Audio flows back after resume.");
        Assert.Contains("a=sendrecv", CallKit.Body(a.Sent(m => CallKit.IsRequest(m, "INVITE")).Last()), StringComparison.Ordinal);

        await holder.HangUpAsync();
        await watching.WithTimeout();
        lock (changes)
        {
            Assert.Contains(new SipHoldState(false, true), changes);
            Assert.Equal(new SipHoldState(false, false), changes[^1]);
        }
    }

    [Fact]
    public async Task HoldBothWays_SecondHoldIsInactive_AndBothResume()
    {
        await using CallStack a = await CallStack.StartAsync("a");
        await using CallStack b = await CallStack.StartAsync("b");
        (SipAudioCall first, SipAudioCall second) = await CallKit.ConnectAsync(a, b);
        await using AudioTap atFirst = AudioTap.Of(first);
        await using AudioTap atSecond = AudioTap.Of(second);

        await first.HoldAsync();
        await CallKit.EventuallyAsync(() => second.IsRemoteHold, "second sees the hold");
        await second.HoldAsync();
        Assert.Contains("a=inactive", CallKit.Body(b.Sent(m => CallKit.IsRequest(m, "INVITE")).Last()), StringComparison.Ordinal);
        Assert.True(first.IsOnHold && first.IsRemoteHold);
        Assert.True(second.IsOnHold && second.IsRemoteHold);

        await first.ResumeAsync();
        Assert.True(first.IsRemoteHold, "The second side still holds.");
        await second.ResumeAsync();
        await CallKit.EventuallyAsync(() => !first.IsRemoteHold && !second.IsRemoteHold, "both resumed");
        Assert.True(await CallKit.CarriesToneAsync(first, atSecond, 450));
        Assert.True(await CallKit.CarriesToneAsync(second, atFirst, 950));
        await first.HangUpAsync();
    }

    [Fact]
    public async Task RemoteHoldWithZeroAddress_FromRawPeer_IsReported()
    {
        await using CallStack a = await CallStack.StartAsync("a");
        await using CallStack b = await CallStack.StartAsync("b");
        SipAudioCall call = CallKit.Dial(a, b.Uri("peer"));
        _ = call.StartOutboundAsync(CallKit.Timeout);
        await using PeerCall peer = await PeerCall.AnswerNextAsync(b);
        await call.WaitForConnectedAsync().WithTimeout();

        peer.Handler.RewriteOffer = sdp => SdpEdits.ZeroConnection(sdp);
        SipModifyOutcome hold = await peer.Session.ModifyAsync().AsTask().WithTimeout();
        Assert.Equal(SipModifyOutcomeKind.Accepted, hold.Kind);
        await CallKit.EventuallyAsync(() => call.IsRemoteHold, "c=0.0.0.0 is a hold");

        peer.Handler.RewriteOffer = null;
        Assert.Equal(SipModifyOutcomeKind.Accepted, (await peer.Session.ModifyAsync().AsTask().WithTimeout()).Kind);
        await CallKit.EventuallyAsync(() => !call.IsRemoteHold, "the resume ends it");

        peer.Handler.RewriteOffer = sdp => SdpEdits.WithDirection(sdp, "inactive");
        Assert.Equal(SipModifyOutcomeKind.Accepted, (await peer.Session.ModifyAsync().AsTask().WithTimeout()).Kind);
        await CallKit.EventuallyAsync(() => call.IsRemoteHold, "inactive is a hold");
        await call.HangUpAsync();
    }

    [Fact]
    public async Task HoldRefusedWith488_CallUnchanged_NextOfferContinuesTheVersion()
    {
        await using CallStack a = await CallStack.StartAsync("a");
        await using CallStack b = await CallStack.StartAsync("b");
        SipAudioCall call = CallKit.Dial(a, b.Uri("peer"));
        _ = call.StartOutboundAsync(CallKit.Timeout);
        await using PeerCall peer = await PeerCall.AnswerNextAsync(b);
        await call.WaitForConnectedAsync().WithTimeout();
        await using AudioTap atCall = AudioTap.Of(call);
        ulong initial = SdpEdits.OriginVersion(peer.Handler.OffersReceived.Single().Sdp);

        peer.Handler.Refuse = (context, _) => context.Kind == SipOfferKind.Reinvite ? SipAnswerResult.Reject(488, "305 peer \"no hold today\"") : null;
        AudioCallException refused = await Assert.ThrowsAsync<AudioCallException>(() => call.HoldAsync().AsTask());
        Assert.Equal(AudioCallFailure.RenegotiationRejected, refused.Reason);
        Assert.False(call.IsOnHold);
        Assert.Equal(AudioCallState.Connected, call.State);
        Assert.True(await peer.Handler.PlaysToneToAsync(atCall, 620), "Audio continues after the refused hold.");
        Assert.True(await CallKit.CarriesToneAsync(call, new AudioTapOf(peer.Handler.Inbound), 840), "Our audio still flows (not gated by the failed hold).");

        peer.Handler.Refuse = null;
        await call.HoldAsync();
        Assert.True(call.IsOnHold);
        ulong[] versions = peer.Handler.OffersReceived.Select(offer => SdpEdits.OriginVersion(offer.Sdp)).ToArray();
        Assert.Equal([initial, initial + 1, initial + 1], versions);
        await call.HangUpAsync();
    }

    [Fact]
    public async Task HoldGlare491_RetriedWithTheRolledBackVersion()
    {
        await using CallStack a = await CallStack.StartAsync("a");
        await using CallStack b = await CallStack.StartAsync("b");
        SipAudioCall call = CallKit.Dial(a, b.Uri("peer"));
        _ = call.StartOutboundAsync(CallKit.Timeout);
        await using PeerCall peer = await PeerCall.AnswerNextAsync(b);
        await call.WaitForConnectedAsync().WithTimeout();
        ulong initial = SdpEdits.OriginVersion(peer.Handler.OffersReceived.Single().Sdp);

        int refusals = 0;
        peer.Handler.Refuse = (context, _) => context.Kind == SipOfferKind.Reinvite && Interlocked.Increment(ref refusals) == 1 ? SipAnswerResult.Reject(491) : null;
        await call.HoldAsync().AsTask().WithTimeout();
        Assert.True(call.IsOnHold);
        Assert.Equal(2, refusals);
        ulong[] versions = peer.Handler.OffersReceived.Select(offer => SdpEdits.OriginVersion(offer.Sdp)).ToArray();
        Assert.Equal([initial, initial + 1, initial + 1], versions);
        await call.HangUpAsync();
    }

    [Fact]
    public async Task Hold_PausesTheRunningPlayback_NothingCountsAsHeardWhileHeld_AndResumeFinishesItWhole()
    {
        await using CallStack a = await CallStack.StartAsync("a");
        await using CallStack b = await CallStack.StartAsync("b");
        (SipAudioCall holder, SipAudioCall held) = await CallKit.ConnectAsync(a, b);
        AudioFormat format = holder.OutboundAudio.PreferredFormat!.Value;
        TimeSpan before = holder.Playback.Played;
        Task<AudioPlaybackResult> playing = holder.PlayAsync(AudioSources.Tone(700, format, TimeSpan.FromSeconds(1.5)));
        await Task.Delay(400);

        await holder.HoldAsync();
        Assert.True(holder.Playback.IsPaused);
        TimeSpan atHold = holder.Playback.Played;
        Assert.InRange(atHold - before, TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(1200));
        await Task.Delay(500);
        Assert.Equal(atHold, holder.Playback.Played);
        Assert.False(playing.IsCompleted);

        // The application's resume does not end the hold's pause; the application pausing too joins it.
        Assert.False(holder.ResumeOutboundAudio());
        Assert.Equal(atHold, (await holder.PauseOutboundAudioAsync()).PausedAt);
        Assert.True(holder.ResumeOutboundAudio());
        Assert.True(holder.Playback.IsPaused);

        await holder.ResumeAsync();
        AudioPlaybackResult result = await playing.WithTimeout();

        Assert.Equal(new AudioPlaybackResult(TimeSpan.FromSeconds(1.5), AudioPlaybackOutcome.Completed), result);
        Assert.Equal(before + TimeSpan.FromSeconds(1.5), holder.Playback.Played);
        Assert.False(holder.Playback.IsPaused);
        await holder.HangUpAsync();
    }

    [Fact]
    public async Task PlaybackStartedWhileHeld_WaitsForTheResume_AndHangUpWhileHeldEndsAtThePausePoint()
    {
        await using CallStack a = await CallStack.StartAsync("a");
        await using CallStack b = await CallStack.StartAsync("b");
        (SipAudioCall holder, SipAudioCall held) = await CallKit.ConnectAsync(a, b);
        AudioFormat format = holder.OutboundAudio.PreferredFormat!.Value;
        await holder.HoldAsync();
        TimeSpan atHold = holder.Playback.Played;

        Task<AudioPlaybackResult> waiting = holder.PlayAsync(AudioSources.Tone(700, format, TimeSpan.FromMilliseconds(300)));
        await Task.Delay(400);
        Assert.False(waiting.IsCompleted);
        Assert.Equal(atHold, holder.Playback.Played);

        await holder.ResumeAsync();
        Assert.Equal(new AudioPlaybackResult(TimeSpan.FromMilliseconds(300), AudioPlaybackOutcome.Completed), await waiting.WithTimeout());

        Task<AudioPlaybackResult> cut = holder.PlayAsync(AudioSources.Tone(700, format, TimeSpan.FromSeconds(2)));
        await Task.Delay(300);
        await holder.HoldAsync();
        TimeSpan played = holder.Playback.Played - atHold - TimeSpan.FromMilliseconds(300);
        await holder.HangUpAsync();

        Assert.Equal(new AudioPlaybackResult(played, AudioPlaybackOutcome.CallEnded), await cut.WithTimeout());
    }
}
