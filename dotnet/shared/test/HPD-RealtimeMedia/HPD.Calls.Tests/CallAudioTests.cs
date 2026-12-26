#nullable enable

using System.Buffers.Binary;
using HPD.Calls;
using HPD.Audio.Primitives;

namespace HPD.Calls.Tests;

public sealed class CallAudioTests
{
    private static readonly AudioFormat Mono8k = TestCall.Pcm8k;
    private static readonly AudioFormat Stereo44k = new() { SampleFormat = AudioSampleFormat.Pcm16, SampleRate = 44100, ChannelCount = 2 };
    private static readonly TimeSpan Frame = TimeSpan.FromMilliseconds(20);

    [Fact]
    public async Task Endpoints_ExistInBothDirections_AndSayWhichWork()
    {
        await using var both = new TestCall("both");
        Assert.Equal(new CallAudioState { CanReceive = true, CanSend = true }, both.Audio.State);
        Assert.Equal(AudioSinkState.Open, both.Audio.Outbound.State);

        await using var sendOnly = new TestCall("send", canReceive: false);
        Assert.False(sendOnly.Audio.State.CanReceive);
        Assert.Equal(AudioSourceState.Open, sendOnly.Audio.Inbound.State);
        Assert.Equal(Mono8k.SampleRate, sendOnly.Audio.Inbound.Format.SampleRate);
        Assert.False(sendOnly.WriteInbound(new AudioFrameView(new byte[320], Mono8k, 160)));

        await using var receiveOnly = new TestCall("receive", canSend: false);
        var target = new RecordingClearableSink(Mono8k);
        receiveOnly.AttachOutboundTarget(target);
        Assert.False(receiveOnly.Audio.State.CanSend);
        Assert.Equal(AudioSinkState.Open, receiveOnly.Audio.Outbound.State);
        Assert.True(receiveOnly.Audio.Outbound.TryWrite(Silence()));
        await receiveOnly.Audio.Outbound.WriteAsync(Silence());
        await receiveOnly.Audio.ClearAsync();
        Assert.Equal(0, target.Count);
    }

    [Fact]
    public async Task Endpoints_BeforeTheCallKindCreatesThem_Throw()
    {
        await using var call = new TestCall("late", createEndpoints: false);

        Assert.Throws<InvalidOperationException>(() => call.Audio.Inbound);
        Assert.Throws<InvalidOperationException>(() => call.Audio.Outbound);
        Assert.Equal(default, call.Audio.State);
        Assert.Throws<InvalidOperationException>(() => call.SetDirections(false, false));
        await call.Audio.ClearAsync();

        call.CreateEndpoints(Mono8k);
        Assert.True(call.Audio.State.CanSend);
        Assert.Throws<InvalidOperationException>(() => call.CreateEndpoints(Mono8k));
    }

    [Fact]
    public async Task StoppedDirections_KeepTheEndpointsOpen_AndDropWhatWaits()
    {
        await using var call = new TestCall("offer");
        IAudioSource inbound = call.Audio.Inbound;
        IAudioSink outbound = call.Audio.Outbound;
        var target = new RecordingClearableSink(Mono8k);
        call.AttachOutboundTarget(target);
        Assert.True(call.WriteInbound(new AudioFrameView(new byte[320], Mono8k, 160)));

        call.SetDirections(canReceive: false, canSend: false);

        Assert.Same(inbound, call.Audio.Inbound);
        Assert.Same(outbound, call.Audio.Outbound);
        Assert.Equal(default, call.Audio.State);
        Assert.False(call.WriteInbound(new AudioFrameView(new byte[320], Mono8k, 160)));
        Assert.False(inbound.TryRead(out _));
        Assert.Equal(AudioSourceState.Open, inbound.State);
        Assert.Equal(AudioSinkState.Open, outbound.State);
        Assert.True(outbound.TryWrite(Silence()));
        await outbound.WriteAsync(Silence());
        Assert.Equal(0, target.Count);

        await call.HangUpAsync();
        Assert.Empty(await ReadAllAsync(call).WaitAsync(Wait.Timeout));
        Assert.Equal(AudioSinkState.Completed, outbound.State);
    }

    [Fact]
    public async Task InboundAudioSink_LeavesACompletedSource_AndReadAudioThrows()
    {
        var sink = new CountingViewSink();
        await using var call = new TestCall("sink", inboundSink: sink);

        Assert.True(call.Audio.State.CanReceive);
        Assert.Equal(AudioSourceState.Completed, call.Audio.Inbound.State);
        Assert.True(call.WriteInbound(new AudioFrameView(new byte[320], Mono8k, 160)));
        Assert.Equal(1, sink.Count);
        InvalidOperationException refused = Assert.Throws<InvalidOperationException>(() => call.Audio.ReadAsync());
        Assert.Contains("InboundAudioSink", refused.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReadAudio_YieldsInboundFrames_AndEndsWhenTheCallEnds()
    {
        var call = new TestCall("read");
        call.Connect();
        Task<List<AudioFrame>> reading = ReadAllAsync(call);
        byte[] pcm = new byte[320];
        pcm[0] = 7;
        Assert.True(call.WriteInbound(new AudioFrameView(pcm, Mono8k, 160)));
        Assert.True(call.WriteInbound(new AudioFrameView(new byte[320], Mono8k, 160)));
        await Task.Delay(50);

        await call.HangUpAsync();
        List<AudioFrame> frames = await reading.WaitAsync(Wait.Timeout);

        Assert.Equal(2, frames.Count);
        Assert.Equal(7, frames[0].Data.Span[0]);
    }

    [Fact]
    public async Task ReadAudio_OnACallThatDoesNotReceive_WaitsUntilTheCallEnds()
    {
        var call = new TestCall("none", canReceive: false);
        Task<List<AudioFrame>> reading = ReadAllAsync(call);

        Assert.False(reading.IsCompleted);
        await call.HangUpAsync();

        Assert.Empty(await reading.WaitAsync(Wait.Timeout));
    }

    [Fact]
    public async Task ReadAudio_StopsOnCancellation()
    {
        await using var call = new TestCall("cancel");
        using var cancel = new CancellationTokenSource(50);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            await foreach (AudioFrame _ in call.Audio.ReadAsync(cancel.Token))
            {
            }
        });
    }

    [Fact]
    public async Task ReadAudio_WithTheHandlersToken_EndsWithoutAnException_WhenTheCallEnds()
    {
        // The host cancels the handler's token when the call ends; code after the read loop still runs.
        bool afterLoop = false;
        await using var host = new CallHost(async (c, ct) =>
        {
            await foreach (AudioFrame _ in c.Audio.ReadAsync(ct))
            {
            }

            afterLoop = true;
        });
        TestCall call = await host.AdmitAsync("ends", "test", _ => Task.FromResult(new TestCall("ends")));
        call.Connect();
        await Task.Delay(50);

        // Failing ends the call and cancels the handler's token before the inbound side completes.
        call.FailWith(CallFailure.MediaTimeout);
        await Wait.UntilAsync(() => afterLoop);
    }

    [Fact]
    public async Task Play_WritesA100MsLeadAtOnce_ThenOne20MsFramePerTick_OnTheCallsClock()
    {
        var clock = new TestTimeProvider();
        await using var call = new TestCall("pace", clock: clock);
        var target = new RecordingClearableSink(Mono8k, clock);
        call.AttachOutboundTarget(target);
        call.Connect();
        short[] samples = Ramp(8000 / 50 * 12);

        // The lead: five frames before the clock moves at all, and no sixth until a tick is due.
        Task<AudioPlaybackResult> playing = call.Audio.PlayAsync(samples, Mono8k);
        await target.WaitForFramesAsync(5, Wait.Timeout);
        await Task.Delay(50);
        Assert.Equal(5, target.Count);

        // Then exactly one frame per 20 ms, never early: each arrives on the tick that makes it due.
        for (int frame = 5; frame < 12; frame++)
        {
            for (int ms = 0; ms < 19; ms++)
            {
                await Wait.UntilAsync(() => clock.ArmedTimers > 0);
                clock.Advance(TimeSpan.FromMilliseconds(1));
            }

            await Task.Delay(10);
            Assert.Equal(frame, target.Count);
            clock.Advance(TimeSpan.FromMilliseconds(1));
            await target.WaitForFramesAsync(frame + 1, Wait.Timeout);
        }

        AudioPlaybackResult result = await playing.WaitAsync(Wait.Timeout);
        Assert.Equal(new AudioPlaybackResult(TimeSpan.FromMilliseconds(240), AudioPlaybackOutcome.Completed), result);

        List<(byte[] Data, TimeSpan At)> frames = target.Frames;
        Assert.Equal(12, frames.Count);
        Assert.All(frames.Take(5), frame => Assert.Equal(TimeSpan.Zero, frame.At));
        for (int i = 5; i < frames.Count; i++)
        {
            Assert.Equal(TimeSpan.FromMilliseconds(20 * (i - 4)), frames[i].At);
        }

        Assert.All(frames, frame => Assert.Equal(320, frame.Data.Length));
        Assert.Equal(samples, target.Samples());
        Assert.Equal(1, target.Flushes);
    }

    [Fact]
    public async Task Play_AfterAClear_WritesItsLeadAtOnceAgain()
    {
        var clock = new TestTimeProvider();
        await using var call = new TestCall("relead", clock: clock);
        var target = new RecordingClearableSink(Mono8k, clock) { HoldQueue = true };
        call.AttachOutboundTarget(target);
        call.Connect();

        Task<AudioPlaybackResult> first = call.Audio.PlayAsync(new short[8000], Mono8k);
        await target.WaitForFramesAsync(5, Wait.Timeout);
        clock.Advance(Frame);
        await target.WaitForFramesAsync(6, Wait.Timeout);
        AudioPlaybackClear cut = await call.Audio.ClearAsync();
        Assert.Equal(AudioPlaybackOutcome.Cleared, (await first.WaitAsync(Wait.Timeout)).Outcome);
        Assert.Equal(TimeSpan.FromMilliseconds(120), cut.Discarded);
        Assert.Equal(TimeSpan.Zero, target.QueuedDuration);

        // The clear dropped the lead with the queue; the next playback rebuilds it at once, without the clock moving.
        Task<AudioPlaybackResult> second = call.Audio.PlayAsync(new short[8000], Mono8k);
        await target.WaitForFramesAsync(11, Wait.Timeout);
        await Task.Delay(50);
        Assert.Equal(11, target.Count);
        Assert.Equal(TimeSpan.FromMilliseconds(100), target.QueuedDuration);
        Assert.All(target.Frames.Skip(6), frame => Assert.Equal(Frame, frame.At));

        await call.HangUpAsync();
        Assert.Equal(AudioPlaybackOutcome.CallEnded, (await second.WaitAsync(Wait.Timeout)).Outcome);
    }

    [Fact]
    public async Task Play_ResamplesA44kStereoWavTo8kMono()
    {
        await using var call = new TestCall("resample");
        var target = new RecordingClearableSink(Mono8k);
        call.AttachOutboundTarget(target);
        call.Connect();
        using var wav = new MemoryStream(Wav(Stereo44k, Sine(Stereo44k, 400, TimeSpan.FromMilliseconds(500))));
        await using var source = new WavAudioSource(wav, leaveOpen: false);

        await call.Audio.PlayAsync(source).WaitAsync(TimeSpan.FromSeconds(20));

        short[] played = target.Samples();
        Assert.InRange(played.Length, 4000, 4000 + 160 * 2);
        Assert.Equal(0, played.Length % 160);
        double measured = DominantFrequency(played.AsSpan(800, 2400), 8000);
        Assert.InRange(measured, 390, 410);
    }

    [Fact]
    public async Task Play_MixesMoreThanTwoChannelsIntoMono()
    {
        await using var call = new TestCall("surround");
        var target = new RecordingClearableSink(Mono8k);
        call.AttachOutboundTarget(target);
        call.Connect();
        var six = new AudioFormat { SampleFormat = AudioSampleFormat.Pcm16, SampleRate = 8000, ChannelCount = 6 };
        short[] samples = new short[160 * 6];
        for (int i = 0; i < 160; i++)
        {
            for (int c = 0; c < 6; c++)
            {
                samples[(i * 6) + c] = (short)(c * 600);
            }
        }

        await call.Audio.PlayAsync(samples, six).WaitAsync(Wait.Timeout);

        Assert.All(target.Samples(), sample => Assert.Equal(1500, sample));
    }

    [Fact]
    public async Task Play_UpMixesMonoToAStereoCall()
    {
        var stereo8k = Mono8k with { ChannelCount = 2 };
        await using var call = new TestCall("upmix", format: stereo8k);
        var target = new RecordingClearableSink(stereo8k);
        call.AttachOutboundTarget(target);
        call.Connect();

        await call.Audio.PlayAsync(Ramp(160), Mono8k).WaitAsync(Wait.Timeout);

        short[] played = target.Samples();
        Assert.Equal(320, played.Length);
        for (int i = 0; i < 160; i++)
        {
            Assert.Equal(played[2 * i], played[(2 * i) + 1]);
        }
    }

    [Fact]
    public async Task Play_AnUnsupportedRate_IsRefusedNamingTheRate()
    {
        await using var call = new TestCall("rate");
        call.Connect();
        var odd = new AudioFormat { SampleFormat = AudioSampleFormat.Pcm16, SampleRate = 11025, ChannelCount = 1 };

        NotSupportedException refused = Assert.Throws<NotSupportedException>(() => { _ = call.Audio.PlayAsync(new short[441], odd); });
        Assert.Contains("11025", refused.Message, StringComparison.Ordinal);

        await using var source = new FixedSource(odd, 2);
        NotSupportedException fromSource = await Assert.ThrowsAsync<NotSupportedException>(() => call.Audio.PlayAsync(source));
        Assert.Contains("11025", fromSource.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Play_RefusesPartialSampleFrames()
    {
        await using var call = new TestCall("partial");
        Assert.Throws<ArgumentException>(() => { _ = call.Audio.PlayAsync(new short[3], Mono8k with { ChannelCount = 2 }); });
        Assert.Throws<ArgumentNullException>(() => { _ = call.Audio.PlayAsync(null!); });
    }

    [Fact]
    public async Task Play_KeepsAtMost200MsQueued_AndAClearStopsItWithTheCut()
    {
        var clock = new TestTimeProvider();
        await using var call = new TestCall("queue", clock: clock);
        var target = new RecordingClearableSink(Mono8k, clock) { HoldQueue = true };
        call.AttachOutboundTarget(target);
        call.Connect();

        Task<AudioPlaybackResult> playing = call.Audio.PlayAsync(new short[8000], Mono8k);
        for (int tick = 0; tick < 30; tick++)
        {
            await Wait.UntilAsync(() => clock.ArmedTimers > 0);
            clock.Advance(Frame);
            await Task.Delay(5);
        }

        await Wait.UntilAsync(() => target.Count == 10);
        await Task.Delay(50);
        Assert.Equal(10, target.Count);
        Assert.Equal(TimeSpan.FromMilliseconds(200), target.QueuedDuration);

        // The sink tracks no playback, so what it was handed counts as played; it reports dropping its 200 ms queue.
        AudioPlaybackClear cut = await call.Audio.ClearAsync();
        Assert.Equal(new AudioPlaybackClear(TimeSpan.FromMilliseconds(200), TimeSpan.FromMilliseconds(200)), cut);
        AudioPlaybackResult result = await playing.WaitAsync(Wait.Timeout);
        Assert.Equal(new AudioPlaybackResult(TimeSpan.FromMilliseconds(200), AudioPlaybackOutcome.Cleared), result);
        Assert.Equal(1, target.Clears);
        Assert.Equal(10, target.Count);
    }

    [Fact]
    public async Task Play_TheCallEndingMidPlay_EndsWithCallEnded()
    {
        var clock = new TestTimeProvider();
        var call = new TestCall("end", clock: clock);
        var target = new RecordingClearableSink(Mono8k, clock);
        call.AttachOutboundTarget(target);
        call.Connect();

        Task<AudioPlaybackResult> playing = call.Audio.PlayAsync(new short[8000], Mono8k);
        await target.WaitForFramesAsync(1, Wait.Timeout);
        await call.HangUpAsync();

        AudioPlaybackResult result = await playing.WaitAsync(Wait.Timeout);
        Assert.Equal(AudioPlaybackOutcome.CallEnded, result.Outcome);
        Assert.Equal(TimeSpan.FromMilliseconds(20) * target.Count, result.Played);
    }

    [Fact]
    public async Task Play_TheCallFailingMidPlay_EndsWithCallEnded()
    {
        var clock = new TestTimeProvider();
        await using var call = new TestCall("fail", clock: clock);
        var target = new RecordingClearableSink(Mono8k, clock);
        call.AttachOutboundTarget(target);
        call.Connect();

        Task<AudioPlaybackResult> playing = call.Audio.PlayAsync(new short[8000], Mono8k);
        await target.WaitForFramesAsync(1, Wait.Timeout);
        call.FailWith(CallFailure.MediaTimeout);

        AudioPlaybackResult result = await playing.WaitAsync(Wait.Timeout);
        Assert.Equal(AudioPlaybackOutcome.CallEnded, result.Outcome);
    }

    [Fact]
    public async Task Play_AfterTheCallEnded_OrOnACallThatDoesNotSend_ThrowsInvalidState()
    {
        var ended = new TestCall("ended");
        await ended.HangUpAsync();
        Assert.Equal(CallFailure.InvalidState, Assert.Throws<CallException>(() => { _ = ended.Audio.PlayAsync(new short[160], Mono8k); }).Reason);

        await using var silent = new TestCall("silent", canSend: false);
        Assert.Equal(CallFailure.InvalidState, Assert.Throws<CallException>(() => { _ = silent.Audio.PlayAsync(new short[160], Mono8k); }).Reason);
    }

    [Fact]
    public async Task Play_Cancellation_StopsPlayingWithCanceled()
    {
        var clock = new TestTimeProvider();
        await using var call = new TestCall("cancel", clock: clock);
        var target = new RecordingClearableSink(Mono8k, clock);
        call.AttachOutboundTarget(target);
        call.Connect();
        using var cancel = new CancellationTokenSource();

        Task<AudioPlaybackResult> playing = call.Audio.PlayAsync(new short[8000], Mono8k, cancel.Token);
        await target.WaitForFramesAsync(1, Wait.Timeout);
        cancel.Cancel();

        AudioPlaybackResult result = await playing.WaitAsync(Wait.Timeout);
        Assert.Equal(AudioPlaybackOutcome.Canceled, result.Outcome);
        Assert.Equal(TimeSpan.FromMilliseconds(20) * target.Count, result.Played);
        Assert.Equal(CallState.Connected, call.State);
    }

    [Fact]
    public async Task Play_ASource_CopiesEachFrameBeforeReadingTheNext()
    {
        await using var call = new TestCall("reuse");
        var target = new RecordingClearableSink(Mono8k);
        call.AttachOutboundTarget(target);
        call.Connect();
        await using var source = new ReusingSource(Mono8k, frames: 5);

        await call.Audio.PlayAsync(source).WaitAsync(Wait.Timeout);

        short[] played = target.Samples();
        Assert.Equal(5 * 160, played.Length);
        for (int frame = 0; frame < 5; frame++)
        {
            Assert.All(played.AsSpan(frame * 160, 160).ToArray(), sample => Assert.Equal((short)(frame + 1), sample));
        }
    }

    [Fact]
    public async Task Play_ATone_PadsTheLastFrameWithSilence()
    {
        await using var call = new TestCall("tone");
        var target = new RecordingClearableSink(Mono8k);
        call.AttachOutboundTarget(target);
        call.Connect();

        await call.Audio.PlayAsync(AudioSources.Tone(440, Mono8k, TimeSpan.FromMilliseconds(50))).WaitAsync(Wait.Timeout);

        short[] played = target.Samples();
        Assert.Equal(3 * 160, played.Length);
        Assert.All(played.AsSpan(400).ToArray(), sample => Assert.Equal(0, sample));
    }

    private static AudioFrame Silence() => new() { Data = new byte[320], Format = Mono8k, SamplesPerChannel = 160 };

    private static async Task<List<AudioFrame>> ReadAllAsync(Call call)
    {
        var frames = new List<AudioFrame>();
        await foreach (AudioFrame frame in call.Audio.ReadAsync())
        {
            frames.Add(frame);
        }

        return frames;
    }

    private static short[] Ramp(int count)
    {
        short[] samples = new short[count];
        for (int i = 0; i < count; i++)
        {
            samples[i] = (short)((i % 2000) - 1000);
        }

        return samples;
    }

    private static short[] Sine(AudioFormat format, double hz, TimeSpan duration)
    {
        int frames = (int)(format.SampleRate * duration.TotalSeconds);
        short[] samples = new short[frames * format.ChannelCount];
        for (int i = 0; i < frames; i++)
        {
            short value = (short)(10000 * Math.Sin(2 * Math.PI * hz * i / format.SampleRate));
            for (int c = 0; c < format.ChannelCount; c++)
            {
                samples[(i * format.ChannelCount) + c] = value;
            }
        }

        return samples;
    }

    private static byte[] Wav(AudioFormat format, short[] samples)
    {
        int dataBytes = samples.Length * 2;
        byte[] wav = new byte[44 + dataBytes];
        "RIFF"u8.CopyTo(wav);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(4), 36 + dataBytes);
        "WAVE"u8.CopyTo(wav.AsSpan(8));
        "fmt "u8.CopyTo(wav.AsSpan(12));
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(16), 16);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(20), 1);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(22), (short)format.ChannelCount);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(24), format.SampleRate);
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(28), format.SampleRate * format.ChannelCount * 2);
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(32), (short)(format.ChannelCount * 2));
        BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(34), 16);
        "data"u8.CopyTo(wav.AsSpan(36));
        BinaryPrimitives.WriteInt32LittleEndian(wav.AsSpan(40), dataBytes);
        for (int i = 0; i < samples.Length; i++)
        {
            BinaryPrimitives.WriteInt16LittleEndian(wav.AsSpan(44 + (2 * i)), samples[i]);
        }

        return wav;
    }

    // Counts zero crossings: enough to tell a 400 Hz tone from an aliased or wrongly resampled one.
    private static double DominantFrequency(ReadOnlySpan<short> samples, int rate)
    {
        int crossings = 0;
        for (int i = 1; i < samples.Length; i++)
        {
            if ((samples[i - 1] < 0) != (samples[i] < 0))
            {
                crossings++;
            }
        }

        return crossings / 2.0 / ((double)samples.Length / rate);
    }

    private sealed class CountingViewSink : IAudioFrameViewSink
    {
        public int Count { get; private set; }

        public bool TryWrite(in AudioFrameView frame)
        {
            Count++;
            return true;
        }
    }

    /// <summary>A source that returns the same buffer for every frame, overwritten before each read, as many decoders do.</summary>
    internal sealed class ReusingSource(AudioFormat format, int frames) : IAudioSource
    {
        private readonly byte[] buffer = new byte[format.SampleRate / 50 * format.ChannelCount * 2];
        private int index;

        public AudioFormat Format => format;

        public bool CanChangeFormat => false;

        public AudioSourceState State => index >= frames ? AudioSourceState.Completed : AudioSourceState.Open;

        public bool TryRead(out AudioFrame frame)
        {
            if (index >= frames)
            {
                frame = default;
                return false;
            }

            index++;
            short value = (short)Math.Min(index, short.MaxValue);
            for (int i = 0; i < buffer.Length; i += 2)
            {
                BinaryPrimitives.WriteInt16LittleEndian(buffer.AsSpan(i), value);
            }

            frame = new AudioFrame { Data = buffer, Format = format, SamplesPerChannel = buffer.Length / 2 / format.ChannelCount };
            return true;
        }

        public ValueTask<AudioReadResult> ReadAsync(CancellationToken cancellationToken = default) =>
            new(TryRead(out AudioFrame frame) ? new AudioReadResult { HasFrame = true, Frame = frame } : new AudioReadResult { HasFrame = false });

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FixedSource(AudioFormat format, int frames) : IAudioSource
    {
        private readonly ReusingSource inner = new(format, frames);

        public AudioFormat Format => format;

        public bool CanChangeFormat => false;

        public AudioSourceState State => inner.State;

        public bool TryRead(out AudioFrame frame) => inner.TryRead(out frame);

        public ValueTask<AudioReadResult> ReadAsync(CancellationToken cancellationToken = default) => inner.ReadAsync(cancellationToken);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
