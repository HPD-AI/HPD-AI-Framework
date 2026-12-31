#nullable enable

using System.Buffers.Binary;
using System.Runtime.InteropServices;
using HPD.Audio.Primitives;

namespace HPD.Calls.Tests;

/// <summary>Two audios of one call, each driven by its own <see cref="CallAudioRoute"/>: nothing done to one shows on the other.</summary>
public sealed class CallAudioRouteTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
    private static readonly AudioFormat Pcm8k = TestCall.Pcm8k;
    private static readonly AudioFormat Pcm16k = new() { SampleFormat = AudioSampleFormat.Pcm16, SampleRate = 16000, ChannelCount = 1 };

    [Fact]
    public async Task EndpointsSinkAndCapacity_AreEachAudiosOwn()
    {
        var direct = new CountingViewSink();
        await using var call = new TwoAudioCall(configureOther: route => route.SetInboundOptions(direct, 1));

        Assert.Equal(Pcm8k, call.Voice.Format);
        Assert.Equal(Pcm16k, call.Other.Format);
        Assert.NotSame(call.Voice.Audio.Outbound, call.Other.Audio.Outbound);
        Assert.Equal(Pcm16k, call.Other.Audio.Outbound.PreferredFormat);
        // Only the audio with a sink of its own has nothing to read.
        Assert.NotNull(call.Voice.Audio.ReadAsync());
        Assert.Throws<InvalidOperationException>(() => call.Other.Audio.ReadAsync());

        Assert.True(Receive(call.Other, Pcm16k, 7));
        Assert.Equal(1, direct.Frames);
        Assert.False(call.Voice.Audio.Inbound.TryRead(out _));

        Assert.True(Receive(call.Voice, Pcm8k, 5));
        Assert.Equal(1, direct.Frames);
        Assert.True(call.Voice.Audio.Inbound.TryRead(out AudioFrame voiced));
        Assert.Equal(5, BinaryPrimitives.ReadInt16LittleEndian(voiced.Data.Span));
    }

    [Fact]
    public async Task CapacityOfOneAudio_DoesNotBoundTheOther()
    {
        await using var call = new TwoAudioCall(configureOther: route => route.SetInboundOptions(null, 1));
        for (short i = 0; i < 4; i++)
        {
            Receive(call.Voice, Pcm8k, i);
            Receive(call.Other, Pcm16k, i);
        }

        Assert.Equal(4, Drain(call.Voice.Audio.Inbound));
        Assert.Equal(1, Drain(call.Other.Audio.Inbound));
    }

    [Fact]
    public async Task DirectionsAttachmentOpeningAndStatistics_AreEachAudiosOwn()
    {
        await using var call = new TwoAudioCall();
        var voiceSink = new RecordingSink(Pcm8k);
        var otherSink = new RecordingSink(Pcm16k);
        call.Voice.AttachOutbound(voiceSink);
        call.Other.AttachOutbound(otherSink);
        call.Voice.OpenOutbound();

        Assert.True(call.Voice.Audio.Outbound.TryWrite(Frame(Pcm8k)));
        Assert.True(call.Other.Audio.Outbound.TryWrite(Frame(Pcm16k)));
        Assert.Equal(1, voiceSink.Frames);
        Assert.Equal(0, otherSink.Frames);

        call.Other.OpenOutbound();
        Assert.True(call.Other.Audio.Outbound.TryWrite(Frame(Pcm16k)));
        Assert.Equal(1, otherSink.Frames);
        Assert.Equal(1, voiceSink.Frames);

        call.Other.SetDirections(canReceive: false, canSend: false);
        Assert.Equal(new CallAudioState { CanReceive = true, CanSend = true }, call.Voice.Audio.State);
        Assert.Equal(default, call.Other.Audio.State);
        Assert.True(Receive(call.Voice, Pcm8k, 1));
        Assert.False(Receive(call.Other, Pcm16k, 1));
        Assert.True(call.Voice.Audio.Outbound.TryWrite(Frame(Pcm8k)));
        Assert.True(call.Other.Audio.Outbound.TryWrite(Frame(Pcm16k)));
        Assert.Equal(2, voiceSink.Frames);
        Assert.Equal(1, otherSink.Frames);

        call.Voice.SetStatisticsSource(() => new AudioStatistics { ReceivedPackets = 3 });
        Assert.Equal(3, call.Voice.Audio.Statistics.ReceivedPackets);
        Assert.Equal(default, call.Other.Audio.Statistics);
        call.Other.SetStatisticsSource(() => new AudioStatistics { ReceivedPackets = 9 });
        Assert.Equal(3, call.Voice.Audio.Statistics.ReceivedPackets);
        Assert.Equal(9, call.Other.Audio.Statistics.ReceivedPackets);
    }

    [Fact]
    public async Task CallKindPauseAndClear_TouchOneAudioOnly()
    {
        await using var call = new TwoAudioCall();
        (RecordingSink voiceSink, RecordingSink otherSink) = call.Open();

        await call.Other.PauseForCallKindAsync();
        Assert.True(call.Other.Audio.Playback.IsPaused);
        Assert.False(call.Voice.Audio.Playback.IsPaused);

        Task<AudioPlaybackResult> held = call.Other.Audio.PlayAsync(new short[16000 / 10], Pcm16k);
        AudioPlaybackResult voiced = await call.Voice.Audio.PlayAsync(new short[8000 / 10], Pcm8k).WaitAsync(Timeout);
        Assert.Equal(AudioPlaybackOutcome.Completed, voiced.Outcome);
        Assert.False(held.IsCompleted);
        Assert.Equal(0, otherSink.Frames);
        Assert.Equal(TimeSpan.Zero, call.Other.Audio.Playback.Written);
        int voiceFrames = voiceSink.Frames;

        await call.Voice.Audio.ClearAsync();
        Assert.False(held.IsCompleted);
        Assert.Equal(1, voiceSink.Clears);
        Assert.Equal(0, otherSink.Clears);

        Assert.False(call.Voice.ResumeForCallKind());
        Assert.True(call.Other.ResumeForCallKind());
        Assert.Equal(AudioPlaybackOutcome.Completed, (await held.WaitAsync(Timeout)).Outcome);
        Assert.Equal(5, otherSink.Frames);
        Assert.Equal(voiceFrames, voiceSink.Frames);
    }

    [Fact]
    public async Task End_OfOneAudio_LeavesTheOtherAndTheCallRunning()
    {
        await using var call = new TwoAudioCall();
        (RecordingSink voiceSink, RecordingSink otherSink) = call.Open();
        Task<AudioPlaybackResult> playing = call.Other.Audio.PlayAsync(new short[16000 * 60], Pcm16k);

        await call.Other.EndAsync();
        await call.Other.EndAsync();

        Assert.Equal(AudioPlaybackOutcome.CallEnded, (await playing.WaitAsync(Timeout)).Outcome);
        // A mark placed now learns that the audio ended; one on the voice does not.
        Assert.Equal(AudioPlaybackMarkOutcome.CallEnded, await call.Other.Audio.Playback.Mark().Reached.WaitAsync(Timeout));
        Assert.Equal(AudioPlaybackMarkOutcome.Played, await call.Voice.Audio.Playback.Mark().Reached.WaitAsync(Timeout));
        Assert.False((await call.Other.Audio.Inbound.ReadAsync()).HasFrame);
        Assert.False(call.Other.Audio.Outbound.TryWrite(Frame(Pcm16k)));
        Assert.Equal(default, call.Other.Audio.State);
        await foreach (CallAudioState _ in call.Other.Audio.ReadStatesAsync().WithCancellation(new CancellationTokenSource(Timeout).Token))
        {
        }

        call.Other.SetDirections(canReceive: true, canSend: true);
        Assert.Equal(default, call.Other.Audio.State);
        await Assert.ThrowsAsync<CallException>(() => call.Other.Audio.PlayAsync(new short[160], Pcm16k));

        Assert.Equal(CallState.Connected, call.State);
        Assert.True(call.Voice.Audio.State is { CanReceive: true, CanSend: true });
        Assert.True(Receive(call.Voice, Pcm8k, 4));
        Assert.True(call.Voice.Audio.Inbound.TryRead(out _));
        int before = voiceSink.Frames;
        AudioPlaybackResult voiced = await call.Voice.Audio.PlayAsync(new short[8000 / 10], Pcm8k).WaitAsync(Timeout);
        Assert.Equal(AudioPlaybackOutcome.Completed, voiced.Outcome);
        Assert.Equal(before + 5, voiceSink.Frames);
        Assert.True(otherSink.Frames > 0);

        await call.HangUpAsync();
        Assert.False((await call.Voice.Audio.Inbound.ReadAsync()).HasFrame);
        Assert.False(call.Voice.Audio.Outbound.TryWrite(Frame(Pcm8k)));
    }

    [Fact]
    public async Task Support_IsOncePerAudio_AndOnlyForTheCallsOwn()
    {
        await using var call = new TwoAudioCall();
        await using var stranger = new TwoAudioCall();

        Assert.Throws<InvalidOperationException>(() => call.Take(call.Voice.Audio));
        Assert.Throws<ArgumentException>(() => call.Take(stranger.Voice.Audio));
        Assert.Throws<InvalidOperationException>(() => call.Voice.SetInboundOptions(null, 3));
    }

    private static bool Receive(CallAudioRoute route, AudioFormat format, short value)
    {
        var samples = new short[format.SampleRate / 50];
        samples.AsSpan().Fill(value);
        return route.InboundSink!.TryWrite(new AudioFrameView(MemoryMarshal.AsBytes(samples.AsSpan()), format, samples.Length));
    }

    private static AudioFrame Frame(AudioFormat format) => new()
    {
        Data = new byte[format.SampleRate / 50 * 2],
        Format = format,
        SamplesPerChannel = format.SampleRate / 50
    };

    private static int Drain(IAudioSource source)
    {
        int frames = 0;
        while (source.TryRead(out _))
        {
            frames++;
        }

        return frames;
    }

    private sealed record TwoAudioOptions : CallOptions;

    private sealed class TwoAudioCall : Call
    {
        public TwoAudioCall(Action<CallAudioRoute>? configureOther = null)
            : base("two-audios", CallDirection.Inbound, new CallIdentity("test"), new TwoAudioOptions())
        {
            Voice = SupportAudio(Audio);
            Other = SupportAudio(AddAudio());
            configureOther?.Invoke(Other);
            Voice.CreateEndpoints(Pcm8k, canReceive: true, canSend: true);
            Other.CreateEndpoints(Pcm16k, canReceive: true, canSend: true);
            SetConnected();
        }

        public CallAudioRoute Voice { get; }

        public CallAudioRoute Other { get; }

        public override CallStatistics Statistics => default;

        public CallAudioRoute Take(CallAudio audio) => SupportAudio(audio);

        public (RecordingSink Voice, RecordingSink Other) Open()
        {
            var voice = new RecordingSink(Pcm8k);
            var other = new RecordingSink(Pcm16k);
            Voice.AttachOutbound(voice);
            Other.AttachOutbound(other);
            Voice.OpenOutbound();
            Other.OpenOutbound();
            return (voice, other);
        }

        protected override ValueTask OnClosingAsync() => ValueTask.CompletedTask;
    }

    private sealed class CountingViewSink : IAudioFrameViewSink
    {
        public int Frames { get; private set; }

        public bool TryWrite(in AudioFrameView frame)
        {
            Frames++;
            return true;
        }
    }

    private sealed class RecordingSink(AudioFormat format) : IClearableAudioSink
    {
        private int frames;
        private int clears;

        public int Frames => Volatile.Read(ref frames);

        public int Clears => Volatile.Read(ref clears);

        public AudioFormat? PreferredFormat => format;

        public AudioSinkState State => AudioSinkState.Open;

        public TimeSpan QueuedDuration => TimeSpan.Zero;

        public bool TryWrite(in AudioFrame frame)
        {
            Interlocked.Increment(ref frames);
            return true;
        }

        public ValueTask WriteAsync(AudioFrame frame, CancellationToken cancellationToken = default)
        {
            TryWrite(frame);
            return ValueTask.CompletedTask;
        }

        public ValueTask ClearAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref clears);
            return ValueTask.CompletedTask;
        }

        public ValueTask FlushAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask CompleteAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
