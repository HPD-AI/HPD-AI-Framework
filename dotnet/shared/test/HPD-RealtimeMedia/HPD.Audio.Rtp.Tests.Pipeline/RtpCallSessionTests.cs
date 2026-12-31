#nullable enable

using HPD.Media.TestSupport;
using HPD.Media.RtpTransport;
using HPD.Calls.Rtp;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using HPD.Calls;
using HPD.Audio.Primitives;
using HPD.Audio.Rtp;
using HPD.Media.Rtp.Audio.Sdp;
using HPD.Media.Sdp;
using HPD.Media.Transport;

namespace HPD.Audio.Rtp.Tests.Pipeline;

/// <summary>
/// The audio endpoints of a <see cref="RtpCall"/> outlive its media sessions: they exist from construction,
/// survive session replacement and detachment, keep one PCM format when a replacement session runs at another rate or
/// channel count (resampled and mixed at the call's edge), and send nothing until the call opens its outbound path.
/// </summary>
public sealed class RtpCallSessionTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
    private static readonly AudioFormat Pcm8k = Format(8000, 1);
    private static readonly AudioFormat Stereo48k = Format(48000, 2);

    [Fact]
    public async Task Endpoints_ExistAtConstruction_BeforeAnySession()
    {
        await using var call = new TestRtpCall(Pcm8k);

        Assert.NotNull(call.Audio.Inbound);
        Assert.NotNull(call.Audio.Outbound);
        Assert.Equal(Pcm8k, call.Audio.Outbound!.PreferredFormat);
        Assert.Null(call.GetPipeline(call.Audio));
        Assert.Equal(default, call.Statistics);
        Assert.NotNull(call.SessionSink);
        Assert.Same(call.SessionSink, call.SessionSink);

        // With no session and a closed gate, outbound frames are dropped without error.
        Assert.True(call.Audio.Outbound.TryWrite(Frame(Pcm8k, Tone(8000, 1000, 160, 0))));
        await call.Audio.Outbound.WriteAsync(Frame(Pcm8k, Tone(8000, 1000, 160, 0)));
    }

    [Fact]
    public async Task ReplacementSessionAtAnotherRate_KeepsTheEndpointsAndTheirFormat_BothWays()
    {
        await using var call = new TestRtpCall(Pcm8k);
        IAudioSource inbound = call.Audio.Inbound!;
        IAudioSink outbound = call.Audio.Outbound!;

        // First session: PCMU at the endpoint's own rate.
        MediaSession retired;
        await using (SessionPair first = await SessionPair.StartAsync(RtpAudioCodec.Pcmu(), call.SessionSink))
        {
            retired = first.Call;
            call.Attach(first.Call);
            call.Open();
            Assert.Same(first.Call.Pipeline, call.GetPipeline(call.Audio));
            await AssertOutboundToneAsync(outbound, first.Peer, peerRate: 8000);
            await AssertInboundToneAsync(first.Peer.OutboundAudio!, peerRate: 8000, inbound);
        }

        // Replacement: L16 at 16 kHz. Same endpoints, same 8 kHz format; the call resamples both ways.
        await using SessionPair second = await SessionPair.StartAsync(RtpAudioCodec.L16(16000), call.SessionSink);
        call.Attach(second.Call);
        Assert.Same(second.Call.Pipeline, call.GetPipeline(call.Audio));
        Assert.Same(inbound, call.Audio.Inbound);
        Assert.Same(outbound, call.Audio.Outbound);
        Assert.Equal(Pcm8k, call.Audio.Outbound!.PreferredFormat);

        await AssertOutboundToneAsync(outbound, second.Peer, peerRate: 16000);
        await AssertInboundToneAsync(second.Peer.OutboundAudio!, peerRate: 16000, inbound);

        // The call's counters add up both sessions. The second peer keeps sending, so they only grow: the call's, read after the
        // sessions', is at least theirs and at most a few packets (20 ms each) ahead.
        Assert.True(retired.ReceivedRtpPackets > 0);
        long sessionReceived = retired.ReceivedRtpPackets + second.Call.ReceivedRtpPackets;
        AudioStatistics audio = call.Audio.Statistics;
        Assert.InRange(audio.ReceivedPackets, sessionReceived, sessionReceived + 3);
        Assert.True(second.Call.DroppedRtpPackets >= audio.DroppedPackets);
        Assert.True(second.Call.LostRtpPackets >= audio.LostPackets);
        Assert.Equal(0, audio.LostPackets);
        Assert.Equal(CallMediaKinds.Audio, call.Media);
    }

    [Fact]
    public async Task TwoChannels_RunSideBySide_AndOneEndsWithoutTheOther()
    {
        await using var call = new TestRtpCall(Pcm8k);
        RtpAudioChannel other = call.AddChannel(Stereo48k);
        RtpAudioChannel voice = call.VoiceChannel;
        await using SessionPair second = await SessionPair.StartAsync(RtpAudioCodec.L16(16000), other.InboundSink);
        SessionPair first = await SessionPair.StartAsync(RtpAudioCodec.Pcmu(), voice.InboundSink);
        await using (first)
        {
            call.Attach(first.Call);
            call.Open();

            // The voice flows while the other has no pipeline: nothing shows on the other.
            await AssertOutboundToneAsync(voice.Route.Audio.Outbound, first.Peer, peerRate: 8000);
            await AssertInboundToneAsync(first.Peer.OutboundAudio!, peerRate: 8000, voice.Route.Audio.Inbound);
            Assert.Null(other.Pipeline);
            Assert.Null(call.GetPipeline(other.Route.Audio));
            Assert.Equal(default, other.Route.Audio.Statistics);
            Assert.True(voice.Route.Audio.Statistics.ReceivedPackets > 0);
            Assert.Equal(TimeSpan.Zero, other.Route.Audio.Playback.Written);

            // The second runs beside it, at its own format, to its own peer.
            other.SetPipeline(second.Call.Pipeline);
            other.Route.OpenOutbound();
            Assert.Same(second.Call.Pipeline, call.GetPipeline(other.Route.Audio));
            Assert.Same(first.Call.Pipeline, call.GetPipeline(voice.Route.Audio));
            await AssertOutboundToneAsync(other.Route.Audio.Outbound, Stereo48k, second.Peer, Format(16000, 1));
            await AssertInboundToneAsync(second.Peer.OutboundAudio!, Format(16000, 1), other.Route.Audio.Inbound, Stereo48k);
            Assert.True(other.Route.Audio.Statistics.ReceivedPackets > 0);
            Assert.True(other.Route.Audio.Statistics.ReceivedPackets <= second.Call.ReceivedRtpPackets);

            // Pause, clear and end of the second leave the voice as it was.
            await other.Route.PauseForCallKindAsync();
            await other.Route.Audio.ClearAsync();
            Assert.False(voice.Route.Audio.Playback.IsPaused);
            Assert.Same(second.Call.Pipeline, other.DetachPipeline());
            await other.Route.EndAsync();
            Assert.Same(first.Call.Pipeline, voice.Pipeline);
            Assert.Equal(new CallAudioState { CanReceive = true, CanSend = true }, voice.Route.Audio.State);
            Assert.Equal(default, other.Route.Audio.State);
            Assert.False(other.InboundSink!.TryWrite(View(Stereo48k, Tone(Stereo48k, 1000, 960, 0))));
            await AssertOutboundToneAsync(voice.Route.Audio.Outbound, first.Peer, peerRate: 8000);
            Assert.True(voice.InboundSink!.TryWrite(View(Pcm8k, Tone(8000, 1000, 160, 0))));
        }
    }

    [Fact]
    public async Task AttachedSession_SendsNothingUntilTheOutboundPathOpens()
    {
        await using var call = new TestRtpCall(Pcm8k);
        await using SessionPair pair = await SessionPair.StartAsync(RtpAudioCodec.Pcmu(), call.SessionSink);
        call.Attach(pair.Call);

        // Attached (as for early media) but not open: the application is not heard.
        for (int i = 0; i < 10; i++)
        {
            await call.Audio.Outbound!.WriteAsync(Frame(Pcm8k, Tone(8000, 1000, 160, i * 160)));
        }

        await Task.Delay(300);
        Assert.Equal(0, pair.Peer.ReceivedRtpPackets);

        call.Open();
        await AssertOutboundToneAsync(call.Audio.Outbound!, pair.Peer, peerRate: 8000);
    }

    [Fact]
    public async Task DetachSession_LeavesTheEndpointsWithNoSession_AndReattachResumes()
    {
        await using var call = new TestRtpCall(Pcm8k);
        await using SessionPair pair = await SessionPair.StartAsync(RtpAudioCodec.Pcmu(), call.SessionSink);
        call.Attach(pair.Call);
        call.Open();
        await AssertOutboundToneAsync(call.Audio.Outbound!, pair.Peer, peerRate: 8000);

        Assert.Same(pair.Call.Pipeline, call.Detach());
        Assert.Null(call.GetPipeline(call.Audio));
        Assert.Null(call.Detach());

        // The transport is the call's with or without audio: its figures stay until it is taken away.
        Assert.NotNull(call.Statistics.TargetBitrate);
        call.ReleaseTransport();
        Assert.Equal(default, call.Statistics);

        // The 25 frames written above each left as one packet before the write returned, but the peer may still be
        // reading the last of them: the tone check needs only 20. Count from a settled peer.
        const long received = 25;
        using (var arrival = new CancellationTokenSource(Timeout))
        {
            while (pair.Peer.ReceivedRtpPackets < received)
            {
                await Task.Delay(5, arrival.Token);
            }
        }

        for (int i = 0; i < 10; i++)
        {
            Assert.True(call.Audio.Outbound!.TryWrite(Frame(Pcm8k, Tone(8000, 1000, 160, i * 160))));
        }

        await Task.Delay(300);
        Assert.Equal(received, pair.Peer.ReceivedRtpPackets);

        // Re-attaching keeps the open gate: audio flows again at once.
        call.Attach(pair.Call);
        await AssertOutboundToneAsync(call.Audio.Outbound!, pair.Peer, peerRate: 8000);
    }

    [Fact]
    public async Task ReplacementSessions_StereoToMonoAndBack_KeepTheStereoEndpointsAndTheirFormat_BothWays()
    {
        await using var call = new TestRtpCall(Stereo48k);
        IAudioSource inbound = call.Audio.Inbound!;
        IAudioSink outbound = call.Audio.Outbound!;

        // First session: L16 stereo at 48 kHz, the endpoint's own format.
        await using (SessionPair first = await SessionPair.StartAsync(RtpAudioCodec.L16(48000, 2), call.SessionSink))
        {
            call.Attach(first.Call);
            call.Open();
            await AssertOutboundToneAsync(outbound, Stereo48k, first.Peer, Stereo48k);
            await AssertInboundToneAsync(first.Peer.OutboundAudio!, Stereo48k, inbound, Stereo48k);
        }

        // Replacement: PCMU, mono at 8 kHz. Outbound stereo is mixed down then resampled; inbound mono is resampled
        // then copied to both channels. The endpoints and their stereo 48 kHz format stay.
        await using (SessionPair second = await SessionPair.StartAsync(RtpAudioCodec.Pcmu(), call.SessionSink))
        {
            call.Attach(second.Call);
            Assert.Same(second.Call.Pipeline, call.GetPipeline(call.Audio));
            Assert.Same(inbound, call.Audio.Inbound);
            Assert.Same(outbound, call.Audio.Outbound);
            Assert.Equal(Stereo48k, call.Audio.Outbound!.PreferredFormat);
            await AssertOutboundToneAsync(outbound, Stereo48k, second.Peer, Format(8000, 1));
            await AssertInboundToneAsync(second.Peer.OutboundAudio!, Format(8000, 1), inbound, Stereo48k);
        }

        // And back to stereo 48 kHz: straight through again.
        await using SessionPair third = await SessionPair.StartAsync(RtpAudioCodec.L16(48000, 2), call.SessionSink);
        call.Attach(third.Call);
        Assert.Same(inbound, call.Audio.Inbound);
        Assert.Same(outbound, call.Audio.Outbound);
        Assert.Equal(Stereo48k, call.Audio.Outbound!.PreferredFormat);
        await AssertOutboundToneAsync(outbound, Stereo48k, third.Peer, Stereo48k);
        await AssertInboundToneAsync(third.Peer.OutboundAudio!, Stereo48k, inbound, Stereo48k);
    }

    [Fact]
    public async Task ReplacementSessions_MonoToStereoAndBack_KeepTheMonoEndpointsAndTheirFormat_BothWays()
    {
        await using var call = new TestRtpCall(Pcm8k);
        IAudioSource inbound = call.Audio.Inbound!;
        IAudioSink outbound = call.Audio.Outbound!;

        await using (SessionPair first = await SessionPair.StartAsync(RtpAudioCodec.Pcmu(), call.SessionSink))
        {
            call.Attach(first.Call);
            call.Open();
            await AssertOutboundToneAsync(outbound, first.Peer, peerRate: 8000);
            await AssertInboundToneAsync(first.Peer.OutboundAudio!, peerRate: 8000, inbound);
        }

        // Replacement: L16 stereo at 48 kHz under the mono 8 kHz endpoints. Outbound mono is resampled then copied to
        // both channels; inbound stereo is mixed down then resampled.
        await using (SessionPair second = await SessionPair.StartAsync(RtpAudioCodec.L16(48000, 2), call.SessionSink))
        {
            call.Attach(second.Call);
            Assert.Equal(Pcm8k, call.Audio.Outbound!.PreferredFormat);
            await AssertOutboundToneAsync(outbound, Pcm8k, second.Peer, Stereo48k);
            await AssertInboundToneAsync(second.Peer.OutboundAudio!, Stereo48k, inbound, Pcm8k);
        }

        await using SessionPair third = await SessionPair.StartAsync(RtpAudioCodec.Pcmu(), call.SessionSink);
        call.Attach(third.Call);
        Assert.Same(inbound, call.Audio.Inbound);
        Assert.Same(outbound, call.Audio.Outbound);
        await AssertOutboundToneAsync(outbound, third.Peer, peerRate: 8000);
        await AssertInboundToneAsync(third.Peer.OutboundAudio!, peerRate: 8000, inbound);
    }

    [Fact]
    public async Task SessionInboundSink_MixesStereoDownByAveraging_AndMonoUpByCopying()
    {
        // Stereo frames at a mono endpoint's rate: each output sample is the mean of its two channels.
        var mono = new CollectingViewSink();
        await using (var call = new TestRtpCall(Pcm8k, new TestOptions { Audio = new CallAudioOptions { InboundAudioSink = mono } }))
        {
            Assert.True(call.SessionSink!.TryWrite(View(Format(8000, 2), [1000, 3000, -2000, -4000, 32767, 32767, -32768, -32768, 1, 2])));
            Assert.All(mono.Formats, format => Assert.Equal(Pcm8k, format));
            Assert.Equal(new short[] { 2000, -3000, 32767, -32768, 1 }, mono.Samples.ToArray());
        }

        // Mono frames at a stereo endpoint's rate: each sample goes to both channels.
        var stereo = new CollectingViewSink();
        AudioFormat stereo8k = Format(8000, 2);
        await using (var call = new TestRtpCall(stereo8k, new TestOptions { Audio = new CallAudioOptions { InboundAudioSink = stereo } }))
        {
            Assert.True(call.SessionSink!.TryWrite(View(Format(8000, 1), [5, -7, 32767])));
            Assert.All(stereo.Formats, format => Assert.Equal(stereo8k, format));
            Assert.Equal(new short[] { 5, 5, -7, -7, 32767, 32767 }, stereo.Samples.ToArray());

            // Stereo at 48 kHz then mono at 16 kHz: each new format restarts the resampler, output stays stereo 8 kHz.
            stereo.Clear();
            for (int i = 0; i < 25; i++)
            {
                Assert.True(call.SessionSink.TryWrite(View(Stereo48k, Tone(Stereo48k, 1000, 960, i * 960))));
            }

            for (int i = 0; i < 25; i++)
            {
                Assert.True(call.SessionSink.TryWrite(View(Format(16000, 1), Tone(16000, 1000, 320, i * 320))));
            }

            Assert.All(stereo.Formats, format => Assert.Equal(stereo8k, format));
            AssertToneOnEveryChannel([.. stereo.Samples], stereo8k, 1000);
        }
    }

    [Fact]
    public async Task SetSession_ConvertsOutboundChannelsWithoutResampling_AtTheSameRate()
    {
        await using var call = new TestRtpCall(Format(16000, 2));
        await using SessionPair mono = await SessionPair.StartAsync(RtpAudioCodec.L16(16000), call.SessionSink);
        call.Attach(mono.Call);
        call.Open();
        await AssertOutboundToneAsync(call.Audio.Outbound!, Format(16000, 2), mono.Peer, Format(16000, 1));
        await AssertInboundToneAsync(mono.Peer.OutboundAudio!, Format(16000, 1), call.Audio.Inbound!, Format(16000, 2));
    }

    [Fact]
    public async Task SetSession_RefusesARateTheResamplerCannotReach()
    {
        await using var call = new TestRtpCall(Pcm8k);
        await using SessionPair odd = await SessionPair.StartAsync(RtpAudioCodec.L16(22050), inbound: null);

        ArgumentException refused = Assert.Throws<ArgumentException>(() => call.Attach(odd.Call));
        Assert.Contains("22050", refused.Message, StringComparison.Ordinal);
        Assert.Null(call.GetPipeline(call.Audio));
    }

    [Fact]
    public async Task SessionInboundSink_PassesTheEndpointRate_ResamplesOthers_AndDropsWhatCannotConvert()
    {
        var collected = new CollectingViewSink();
        await using var call = new TestRtpCall(Pcm8k, new TestOptions { Audio = new CallAudioOptions { InboundAudioSink = collected } });
        IAudioFrameViewSink sink = call.SessionSink!;

        // 8 kHz passes through untouched.
        short[] native = Tone(8000, 1000, 160, 0);
        Assert.True(sink.TryWrite(View(Format(8000, 1), native)));
        Assert.Equal(160, collected.Samples.Count);
        Assert.Equal(native, collected.Samples.ToArray());

        // 16 kHz then 48 kHz: each new rate restarts the resampler; output stays 8 kHz with the tone.
        collected.Clear();
        for (int i = 0; i < 25; i++)
        {
            Assert.True(sink.TryWrite(View(Format(16000, 1), Tone(16000, 1000, 320, i * 320))));
        }

        Assert.All(collected.Formats, format => Assert.Equal(Pcm8k, format));
        Assert.InRange(collected.Samples.Count, 25 * 160 - 160, 25 * 160);
        AssertToneDominates([.. collected.Samples], 8000, 1000);

        collected.Clear();
        for (int i = 0; i < 25; i++)
        {
            Assert.True(sink.TryWrite(View(Format(48000, 1), Tone(48000, 1000, 960, i * 960))));
        }

        Assert.All(collected.Formats, format => Assert.Equal(Pcm8k, format));
        AssertToneDominates([.. collected.Samples], 8000, 1000);

        // Back to the endpoint rate: straight through again.
        collected.Clear();
        Assert.True(sink.TryWrite(View(Format(8000, 1), native)));
        Assert.Equal(native, collected.Samples.ToArray());

        // More than two channels cannot be mixed, and an unsupported rate cannot be resampled: both are dropped.
        collected.Clear();
        Assert.False(sink.TryWrite(View(Format(16000, 3), new short[960])));
        Assert.False(sink.TryWrite(View(Format(22050, 1), new short[441])));
        Assert.Empty(collected.Samples);
    }

    [Fact]
    public async Task SessionAlerts_MediaTimeoutFailsTheCall_KeyExpiryIsLeftToTheCallKind()
    {
        await using var call = new TestRtpCall(Pcm8k);

        call.RaiseAlert(RtpTransportAlert.KeyExpired);
        Assert.Null(call.Failure);
        Assert.Equal([RtpTransportAlert.KeyExpired], call.Alerts);

        call.RaiseAlert(RtpTransportAlert.MediaTimeout);
        Assert.Equal(CallFailure.MediaTimeout, call.Failure);
        Assert.Equal(CallState.Failed, call.State);
        Assert.Equal([RtpTransportAlert.KeyExpired, RtpTransportAlert.MediaTimeout], call.Alerts);
    }

    [Fact]
    public async Task SessionAlerts_TheCircuitBreakerStoppingTheTransportFailsTheCallAsMediaCongested()
    {
        // RFC 8083 section 4.5 and design section 4.5: the breaker's stop is final for the transport, so the call ends with MediaCongested.
        await using var call = new TestRtpCall(Pcm8k);

        call.RaiseAlert(RtpTransportAlert.CircuitBreaker);

        Assert.Equal(CallFailure.MediaCongested, call.Failure);
        Assert.Equal(CallState.Failed, call.State);
        Assert.Equal("media_congested", CallMetrics.FailureName(CallFailure.MediaCongested));
    }

    [Fact]
    public async Task Direction_IsWhatTheCallKindPassed()
    {
        await using var call = new TestRtpCall(Pcm8k);
        Assert.Equal(CallDirection.Outbound, call.Direction);
    }

    /// <summary>Writes a 1 kHz tone at the 8 kHz mono endpoint and checks the mono peer hears it at its own rate.</summary>
    private static Task AssertOutboundToneAsync(IAudioSink outbound, MediaSession peer, int peerRate) =>
        AssertOutboundToneAsync(outbound, Pcm8k, peer, Format(peerRate, 1));

    /// <summary>Has the mono peer send a 1 kHz tone at its rate and checks the 8 kHz mono endpoint receives it.</summary>
    private static Task AssertInboundToneAsync(IAudioSink peerOutbound, int peerRate, IAudioSource inbound) =>
        AssertInboundToneAsync(peerOutbound, Format(peerRate, 1), inbound, Pcm8k);

    /// <summary>
    /// Writes a 1 kHz tone (the same on every channel) in the endpoint format and checks the peer hears it in its own
    /// format, on every channel alike.
    /// </summary>
    private static async Task AssertOutboundToneAsync(IAudioSink outbound, AudioFormat endpoint, MediaSession peer, AudioFormat peerFormat)
    {
        const int Frames = 25;
        Task<short[]> heard = ReceiveAsync(peer.InboundAudio!, (Frames - 5) * peerFormat.SampleRate / 50 * peerFormat.ChannelCount, peerFormat);
        int samples = endpoint.SampleRate / 50;
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
        for (int i = 0; i < Frames; i++)
        {
            await timer.WaitForNextTickAsync();
            await outbound.WriteAsync(Frame(endpoint, Tone(endpoint, 1000, samples, i * samples)));
        }

        AssertToneOnEveryChannel(await heard.WaitAsync(Timeout), peerFormat, 1000);
    }

    /// <summary>
    /// Has the peer send a 1 kHz tone (the same on every channel) in its format and checks the endpoint receives it in
    /// the endpoint format, on every channel alike.
    /// </summary>
    private static async Task AssertInboundToneAsync(IAudioSink peerOutbound, AudioFormat peerFormat, IAudioSource inbound, AudioFormat endpoint)
    {
        const int Frames = 25;
        Task<short[]> heard = ReceiveAsync(inbound, (Frames - 5) * endpoint.SampleRate / 50 * endpoint.ChannelCount, endpoint);
        int samples = peerFormat.SampleRate / 50;
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(20));
        for (int i = 0; i < Frames; i++)
        {
            await timer.WaitForNextTickAsync();
            await peerOutbound.WriteAsync(Frame(peerFormat, Tone(peerFormat, 1000, samples, i * samples)));
        }

        AssertToneOnEveryChannel(await heard.WaitAsync(Timeout), endpoint, 1000);
    }

    private static async Task<short[]> ReceiveAsync(IAudioSource source, int count, AudioFormat expected)
    {
        var samples = new List<short>(count);
        using var timeout = new CancellationTokenSource(Timeout);
        while (samples.Count < count)
        {
            AudioReadResult result = await source.ReadAsync(timeout.Token);
            Assert.True(result.HasFrame);
            Assert.Equal(expected, result.Frame.Format);
            ReadOnlySpan<byte> data = result.Frame.Data.Span;
            for (int offset = 0; offset + 1 < data.Length; offset += 2)
            {
                samples.Add(BinaryPrimitives.ReadInt16LittleEndian(data[offset..]));
            }
        }

        return [.. samples];
    }

    /// <summary>Checks the tone dominates each channel of interleaved samples and that stereo channels match closely.</summary>
    private static void AssertToneOnEveryChannel(short[] interleaved, AudioFormat format, double frequency)
    {
        int channels = format.ChannelCount;
        int frames = interleaved.Length / channels;
        var perChannel = new short[channels][];
        for (int channel = 0; channel < channels; channel++)
        {
            perChannel[channel] = new short[frames];
            for (int i = 0; i < frames; i++)
            {
                perChannel[channel][i] = interleaved[(i * channels) + channel];
            }

            AssertToneDominates(perChannel[channel], format.SampleRate, frequency);
        }

        for (int channel = 1; channel < channels; channel++)
        {
            for (int i = 0; i < frames; i++)
            {
                Assert.InRange(perChannel[channel][i] - perChannel[0][i], -1, 1);
            }
        }
    }

    private static void AssertToneDominates(short[] samples, int rate, double frequency)
    {
        double tone = Goertzel(samples, rate, frequency);
        double off = Goertzel(samples, rate, frequency * 2.7);
        Assert.True(tone > 100 * off, $"Tone {tone:E2}, off-tone {off:E2}.");
    }

    private static double Goertzel(ReadOnlySpan<short> samples, int sampleRate, double frequency)
    {
        double coefficient = 2 * Math.Cos(2 * Math.PI * frequency / sampleRate);
        double previous = 0;
        double beforePrevious = 0;
        foreach (short sample in samples)
        {
            double current = sample + (coefficient * previous) - beforePrevious;
            beforePrevious = previous;
            previous = current;
        }

        return (previous * previous) + (beforePrevious * beforePrevious) - (coefficient * previous * beforePrevious);
    }

    private static short[] Tone(int rate, double frequency, int samples, long start)
    {
        var tone = new short[samples];
        for (int i = 0; i < samples; i++)
        {
            tone[i] = (short)(Math.Sin(2 * Math.PI * frequency * (start + i) / rate) * 8000);
        }

        return tone;
    }

    /// <summary>A tone in interleaved samples, the same on every channel of <paramref name="format"/>.</summary>
    private static short[] Tone(AudioFormat format, double frequency, int samplesPerChannel, long start)
    {
        short[] mono = Tone(format.SampleRate, frequency, samplesPerChannel, start);
        if (format.ChannelCount == 1)
        {
            return mono;
        }

        var interleaved = new short[samplesPerChannel * format.ChannelCount];
        for (int i = 0; i < samplesPerChannel; i++)
        {
            for (int channel = 0; channel < format.ChannelCount; channel++)
            {
                interleaved[(i * format.ChannelCount) + channel] = mono[i];
            }
        }

        return interleaved;
    }

    private static AudioFormat Format(int rate, int channels) =>
        new() { SampleFormat = AudioSampleFormat.Pcm16, SampleRate = rate, ChannelCount = channels };

    private static AudioFrame Frame(AudioFormat format, short[] samples) => new()
    {
        Data = System.Runtime.InteropServices.MemoryMarshal.AsBytes(samples.AsSpan()).ToArray(),
        Format = format,
        SamplesPerChannel = samples.Length / format.ChannelCount
    };

    private static AudioFrameView View(AudioFormat format, short[] samples) =>
        new(System.Runtime.InteropServices.MemoryMarshal.AsBytes(samples.AsSpan()), format, samples.Length / format.ChannelCount);

    private sealed record TestOptions : RtpCallOptions;

    private sealed class TestRtpCall : RtpCall
    {
        public TestRtpCall(AudioFormat pcm, TestOptions? options = null)
            : base("rtp-call", CallDirection.Outbound, new CallIdentity("test"), options ?? new TestOptions())
        {
            // A call kind with signaling creates both endpoints up front, before any media is negotiated.
            Voice.Route.CreateEndpoints(pcm, canReceive: true, canSend: true);
        }

        public List<RtpTransportAlert> Alerts { get; } = [];

        public RtpAudioChannel VoiceChannel => Voice;

        public RtpAudioChannel AddChannel(AudioFormat pcm)
        {
            RtpAudioChannel channel = CreateAudioChannel(AddAudio());
            channel.Route.CreateEndpoints(pcm, canReceive: true, canSend: true);
            return channel;
        }

        public IAudioFrameViewSink? SessionSink => Voice.InboundSink;

        public void Attach(MediaSession session)
        {
            SetTransport(session.Transport);
            Voice.SetPipeline(session.Pipeline);
        }

        public AudioPipeline? Detach() => Voice.DetachPipeline();

        public void ReleaseTransport() => SetTransport(null);

        public void Open() => Voice.Route.OpenOutbound();

        public void RaiseAlert(RtpTransportAlert alert) => TransportAlertHandler(alert);

        protected override void OnTransportAlert(RtpTransportAlert alert)
        {
            Alerts.Add(alert);
            base.OnTransportAlert(alert);
        }

        protected override ValueTask OnClosingAsync() => ValueTask.CompletedTask;
    }

    private sealed class CollectingViewSink : IAudioFrameViewSink
    {
        public List<short> Samples { get; } = [];

        public List<AudioFormat> Formats { get; } = [];

        public void Clear()
        {
            Samples.Clear();
            Formats.Clear();
        }

        public bool TryWrite(in AudioFrameView frame)
        {
            Formats.Add(frame.Format);
            ReadOnlySpan<byte> data = frame.Data;
            for (int offset = 0; offset + 1 < data.Length; offset += 2)
            {
                Samples.Add(BinaryPrimitives.ReadInt16LittleEndian(data[offset..]));
            }

            return true;
        }
    }

    /// <summary>Two plain-RTP sessions over loopback UDP: the call's (feeding the call's sink) and the peer's.</summary>
    private sealed class SessionPair : IAsyncDisposable
    {
        private readonly IDatagramPath callPath;
        private readonly IDatagramPath peerPath;

        private SessionPair(MediaSession call, MediaSession peer, IDatagramPath callPath, IDatagramPath peerPath)
        {
            Call = call;
            Peer = peer;
            this.callPath = callPath;
            this.peerPath = peerPath;
        }

        public MediaSession Call { get; }

        public MediaSession Peer { get; }

        public static async Task<SessionPair> StartAsync(RtpAudioCodec codec, IAudioFrameViewSink? inbound)
        {
            var left = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            var right = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            left.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            right.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            var leftPath = new UdpDatagramPath(left, (IPEndPoint)right.LocalEndPoint!);
            var rightPath = new UdpDatagramPath(right, (IPEndPoint)left.LocalEndPoint!);

            var audio = new SdpMediaOfferOptions { Kind = SdpMediaKind.Audio, Formats = new[] { new SdpMediaFormat { RtpMap = codec.RtpMap } } };
            SdpMediaSection offer = SdpMediaNegotiator.CreateOffer(audio, "RTP/AVP");
            Assert.True(SdpMediaNegotiator.TryAnswer(offer, audio, "RTP/AVP", SdpAnswerPolicy.Default, AudioSdpFormatRules.Default, out SdpMediaSection answer));
            Assert.Equal(
                RtpAudioMediaMapStatus.Success,
                RtpAudioMediaMap.TryCreate(RtpAudioMediaMapSide.FromSdp(answer), RtpAudioMediaMapSide.FromSdp(offer), RtpAudioNegotiationRole.Answerer, SdpMediaDirection.SendRecv, answer.Mid, mediaGeneration: 1, previous: null, out RtpAudioMediaMap? map));

            MediaSessionOptions Options(IDatagramPath path, IAudioFrameViewSink? sink) => new()
            {
                Path = path,
                Keying = RtpKeying.None,
                MediaMap = map!,
                Codecs = RtpAudioCodec.Combine([codec]),
                RtcpInterval = TimeSpan.FromMilliseconds(500),
                InboundAudioSink = sink
            };

            MediaSession call = await MediaSession.StartAsync(Options(leftPath, inbound)).AsTask().WaitAsync(Timeout);
            MediaSession peer = await MediaSession.StartAsync(Options(rightPath, null)).AsTask().WaitAsync(Timeout);
            return new SessionPair(call, peer, leftPath, rightPath);
        }

        public async ValueTask DisposeAsync()
        {
            await Call.DisposeAsync();
            await Peer.DisposeAsync();
            await callPath.DisposeAsync();
            await peerPath.DisposeAsync();
        }
    }
}
