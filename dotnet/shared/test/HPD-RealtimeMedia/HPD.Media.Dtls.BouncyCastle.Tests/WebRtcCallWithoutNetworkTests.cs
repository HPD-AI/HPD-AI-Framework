#nullable enable

using System.Diagnostics;
using System.Net;
using HPD.Audio.Primitives;
using HPD.Audio.Rtp;
using HPD.Calls;
using HPD.Calls.Rtp;
using HPD.Calls.WebRTC;
using HPD.Media.WebRTC;
using HPD.RealtimeMedia;
using Xunit;

namespace HPD.Media.Dtls.BouncyCastle.Tests;

/// <summary>
/// A WebRTC call whose peer has no network for a while (design V-S8 section 5.4), with the real ICE consent, circuit breaker and
/// congestion control, in real time: the network is a relay between the two, which is cut and counts what the call sends.
/// </summary>
public sealed class WebRtcCallWithoutNetworkTests
{
    private const int PcmuPayloadType = 0;

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private static WebRtcCallOptions Options(FakeVideoCodecs? codecs = null) => RealtimeMediaDefaults.WebRtc with
    {
        BindAddress = IPAddress.Loopback,
        RtcpInterval = TimeSpan.FromMilliseconds(200),
        Codecs = [RtpAudioCodec.Pcmu()],
        TelephoneEvents = false,
        Video = codecs is null ? null : new RtpVideoOptions { Codecs = codecs }
    };

    [Fact]
    public async Task TwentyFiveSecondsWithoutANetwork_TheSameCallGoesOn_NothingIsSentMeanwhile_AndAPlaybackLosesNothingUnsent()
    {
        var codecs = new FakeVideoCodecs();
        using var relay = new CutRelay();
        await using var peer = new BrowserPeer(waits: true) { Offering = CutRelay.WithoutCandidates, Answering = relay.Redirect };
        WebRtcTransceiver audio = peer.AddAudio();
        WebRtcTransceiver camera = peer.AddVideo();
        WebRtcCall call = await peer.OfferAsync(Options(codecs));
        await peer.ConnectedAsync();
        peer.StartAudio(audio, new Discard());
        BrowserPeer.Received pictures = peer.ReceiveVideo(camera);

        // 40 s of sound, which is 2000 packets of 20 ms.
        const int Packets = 2000;
        var format = new AudioFormat { SampleFormat = AudioSampleFormat.Pcm16, SampleRate = 8000, ChannelCount = 1 };
        short[] tone = new short[Packets * 160];
        for (int i = 0; i < tone.Length; i++)
        {
            tone[i] = (short)(8000 * Math.Sin(2 * Math.PI * 440 * i / 8000));
        }

        Task<AudioPlaybackResult> playing = call.Audio.PlayAsync(tone, format);
        using var stop = new CancellationTokenSource();
        byte mark = 1;
        Task showing = ShowAsync(call, () => Volatile.Read(ref mark), stop.Token);
        await UntilAsync(() => pictures.Marks.Contains((byte)1) && relay.Count(DatagramKind.Rtp, payloadType: PcmuPayloadType) > 100, Timeout);

        long cutAt = Stopwatch.GetTimestamp();
        relay.Cut = true;
        await UntilAsync(() => call.State == CallState.Disconnected, TimeSpan.FromSeconds(12));

        // The hold follows the state by what it takes to stop the playback.
        await Task.Delay(TimeSpan.FromSeconds(1.5));
        long heldAt = Stopwatch.GetTimestamp();
        long keyFrames = call.Video.Statistics.Outbound.Encodings[0].KeyFrames;
        await Task.Delay(TimeSpan.FromSeconds(25) - Stopwatch.GetElapsedTime(cutAt));
        Volatile.Write(ref mark, (byte)2);
        long mendedAt = Stopwatch.GetTimestamp();
        Assert.Equal(CallState.Disconnected, call.State);
        Assert.Equal(0, relay.Count(DatagramKind.Rtp, heldAt, mendedAt));
        Assert.True(relay.Count(DatagramKind.Stun, heldAt, mendedAt) > 0, "Consent checks go on.");
        relay.Cut = false;

        await UntilAsync(() => call.State == CallState.Connected, TimeSpan.FromSeconds(5));
        await UntilAsync(() => pictures.Marks.Contains((byte)2), TimeSpan.FromSeconds(5));
        Assert.True(call.Video.Statistics.Outbound.Encodings[0].KeyFrames > keyFrames, "Pictures start again with a keyframe.");

        AudioPlaybackResult played = await playing.WaitAsync(TimeSpan.FromSeconds(60));
        stop.Cancel();
        await showing;
        Assert.Null(call.Failure);
        Assert.Equal(AudioPlaybackOutcome.Completed, played.Outcome);
        Assert.Equal(TimeSpan.FromSeconds(40), played.Played);

        // Every packet of the sound left once. Those sent while the network was gone before the call knew of it are lost; nothing
        // else of the sound is: it waited.
        int all = relay.Count(DatagramKind.Rtp, payloadType: PcmuPayloadType);
        int intoTheCut = relay.Count(DatagramKind.Rtp, cutAt, mendedAt, PcmuPayloadType);
        Assert.InRange(all, Packets - 5, Packets + 5);
        Assert.InRange(intoTheCut, 0, 500);
    }

    [Fact]
    public async Task AFewConsentChecksLostInARow_DoNotStopTheMedia()
    {
        // As on a network that loses some of everything: the path works, and only three checks are lost one after another.
        using var relay = new CutRelay();
        await using var peer = new BrowserPeer(waits: true) { Offering = CutRelay.WithoutCandidates, Answering = relay.Redirect };
        peer.AddAudio();
        WebRtcCall call = await peer.OfferAsync(Options());
        await peer.ConnectedAsync();
        using var stop = new CancellationTokenSource();
        Task sending = SendAsync(call.Audio.Outbound!, stop.Token);
        await UntilAsync(() => relay.Count(DatagramKind.Rtp) > 20, Timeout);

        relay.RequestsToLose = 3;
        long started = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(13))
        {
            Assert.True(call.State == CallState.Connected, $"{call.State} after {Stopwatch.GetElapsedTime(started).TotalSeconds:F1} s.");
            await Task.Delay(10);
        }

        Assert.Equal(0, relay.RequestsToLose);
        stop.Cancel();
        await sending;
    }

    [Fact]
    public async Task RestartsWhileTheNetworkIsGone_AreAnsweredAtOnce_AndTurnNothingOn()
    {
        using var relay = new CutRelay();
        await using var peer = new BrowserPeer(waits: true) { Offering = CutRelay.WithoutCandidates, Answering = relay.Redirect };
        peer.AddAudio();
        WebRtcCall call = await peer.OfferAsync(Options());
        await peer.ConnectedAsync();
        using var stop = new CancellationTokenSource();
        Task sending = SendAsync(call.Audio.Outbound!, stop.Token);
        await UntilAsync(() => relay.Count(DatagramKind.Rtp) > 20, Timeout);

        relay.Cut = true;
        await UntilAsync(() => call.State == CallState.Disconnected, TimeSpan.FromSeconds(12));
        await Task.Delay(TimeSpan.FromSeconds(1.5));
        long heldAt = Stopwatch.GetTimestamp();

        // Signaling lives: a restart every three seconds, each while the one before still runs.
        for (int i = 0; i < 4; i++)
        {
            long asked = Stopwatch.GetTimestamp();
            await peer.OfferAsync(iceRestart: true);
            Assert.True(Stopwatch.GetElapsedTime(asked) < TimeSpan.FromSeconds(3), "The answer waited for the older restart.");
            await Task.Delay(TimeSpan.FromSeconds(3));
            Assert.Equal(CallState.Disconnected, call.State);
        }

        long mendedAt = Stopwatch.GetTimestamp();
        Assert.Equal(0, relay.Count(DatagramKind.Rtp, heldAt, mendedAt));
        relay.Cut = false;

        await UntilAsync(() => call.State == CallState.Connected, TimeSpan.FromSeconds(8));
        await UntilAsync(() => relay.Count(DatagramKind.Rtp, mendedAt) > 20, TimeSpan.FromSeconds(5));
        Assert.Null(call.Failure);
        stop.Cancel();
        await sending;
    }

    [Fact]
    public async Task ANewerRestartOnANewPath_ReplacesTheRunningOne_AndTheSameCallGoesOnThere()
    {
        using var old = new CutRelay();
        using var fresh = new CutRelay();
        await using var peer = new BrowserPeer(waits: true) { Offering = CutRelay.WithoutCandidates, Answering = old.Redirect };
        peer.AddAudio();
        WebRtcCall call = await peer.OfferAsync(Options());
        await peer.ConnectedAsync();
        using var stop = new CancellationTokenSource();
        Task sending = SendAsync(call.Audio.Outbound!, stop.Token);
        await UntilAsync(() => old.Count(DatagramKind.Rtp) > 20, Timeout);

        // The old network is gone for good; a restart that still knows only it runs.
        old.Cut = true;
        await peer.OfferAsync(iceRestart: true);
        await UntilAsync(() => call.State == CallState.Disconnected, TimeSpan.FromSeconds(12));
        await Task.Delay(TimeSpan.FromSeconds(1.5));
        long heldAt = Stopwatch.GetTimestamp();

        peer.Answering = fresh.Redirect;
        long asked = Stopwatch.GetTimestamp();
        await peer.OfferAsync(iceRestart: true);
        Assert.True(Stopwatch.GetElapsedTime(asked) < TimeSpan.FromSeconds(3), "The answer waited for the older restart.");

        // The older restart alone would have held the newer one back until its own 16 s had run out.
        await UntilAsync(() => call.State == CallState.Connected, TimeSpan.FromSeconds(4));
        await UntilAsync(() => fresh.Count(DatagramKind.Rtp) > 20, TimeSpan.FromSeconds(5));
        Assert.Equal(0, old.Count(DatagramKind.Rtp, heldAt));
        Assert.Null(call.Failure);
        stop.Cancel();
        await sending;
    }

    [Fact]
    public async Task ThirtyFiveSecondsWithoutANetwork_EndsACallThatTakesNobodyBack()
    {
        using var relay = new CutRelay();
        await using var peer = new BrowserPeer(waits: true) { Offering = CutRelay.WithoutCandidates, Answering = relay.Redirect };
        peer.AddAudio();
        WebRtcCall call = await peer.OfferAsync(Options() with { ReturnTimeout = null });
        await peer.ConnectedAsync();
        using var stop = new CancellationTokenSource();
        Task sending = SendAsync(call.Audio.Outbound!, stop.Token);
        await UntilAsync(() => relay.Count(DatagramKind.Rtp) > 20, Timeout);

        long cutAt = Stopwatch.GetTimestamp();
        relay.Cut = true;
        await call.WaitForEndAsync().WaitAsync(TimeSpan.FromSeconds(35));
        TimeSpan after = Stopwatch.GetElapsedTime(cutAt);
        stop.Cancel();
        await sending;

        // 30 s after the last answer, which was at most a few seconds before the cut.
        Assert.InRange(after.TotalSeconds, 24, 31);
        Assert.Equal(CallState.Failed, call.State);
        Assert.Equal(CallFailure.IceFailed, call.Failure);
    }

    /// <summary>A peer connection that sets none of the options, as a LiveKit room's, goes on sending into a silent path.</summary>
    [Fact]
    public async Task APeerConnectionWithoutTheOptions_SendsIntoASilentPath_AsBefore()
    {
        var defaults = new WebRtcPeerConnectionOptions { Dtls = BouncyCastleDtlsSrtpHandshake.ForCalls(), Srtp = null!, Codecs = null!, FormatRules = null! };
        Assert.False(defaults.HoldMediaWhilePathSilent);
        Assert.False(defaults.ReplaceRunningRestart);
        Assert.Null(defaults.ReconnectTimeout);
        Assert.Null(defaults.MediaHeldChanged);

        using var relay = new CutRelay();
        await using var peer = new BrowserPeer { Offering = CutRelay.WithoutCandidates, Answering = relay.Redirect };
        WebRtcTransceiver audio = peer.AddAudio();
        await peer.OfferAsync(Options());
        await peer.ConnectedAsync();
        AudioPipeline pipeline = peer.StartAudio(audio, new Discard());
        using var stop = new CancellationTokenSource();
        Task sending = SendAsync(pipeline.OutboundAudio!, stop.Token);

        relay.Cut = true;
        await UntilAsync(() => peer.Connection.State == WebRtcPeerConnectionState.Disconnected, TimeSpan.FromSeconds(12));
        long silentAt = Stopwatch.GetTimestamp();
        await UntilAsync(() => relay.CountFromPeer(DatagramKind.Rtp, silentAt) > 50, TimeSpan.FromSeconds(3));
        stop.Cancel();
        await sending;
    }

    [Theory]
    [InlineData(8)]
    [InlineData(31)]
    public async Task AReconnectTimeoutOutsideItsRange_IsRefused(int seconds)
    {
        ArgumentOutOfRangeException refused = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => WebRtcCall.OfferAsync(Options() with { ReconnectTimeout = TimeSpan.FromSeconds(seconds) }));
        Assert.Equal("options.ReconnectTimeout", refused.ParamName);
    }

    private static async Task ShowAsync(WebRtcCall call, Func<byte> mark, CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(40));
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                call.Video.Outbound.TryWrite(WebRtcCallVideoTests.Picture(mark()));
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static async Task SendAsync(IAudioSink sink, CancellationToken cancellationToken)
    {
        AudioFormat format = sink.PreferredFormat!.Value;
        int samples = format.SampleRate / 50;
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                _ = sink.TryWrite(new AudioFrame { Data = new byte[samples * format.ChannelCount * 2], Format = format, SamplesPerChannel = samples });
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private static async Task UntilAsync(Func<bool> condition, TimeSpan within)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(clock.Elapsed < within, $"The condition did not hold within {within.TotalSeconds} s.");
            await Task.Delay(20);
        }
    }

    private sealed class Discard : IAudioFrameViewSink
    {
        public bool TryWrite(in AudioFrameView frame) => true;
    }
}
