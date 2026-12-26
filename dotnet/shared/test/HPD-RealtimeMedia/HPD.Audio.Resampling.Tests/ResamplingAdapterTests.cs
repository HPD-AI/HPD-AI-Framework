#nullable enable

using System.Runtime.InteropServices;
using HPD.Audio.Primitives;
using HPD.Audio.Resampling;

namespace HPD.Audio.Resampling.Tests;

public sealed class ResamplingAdapterTests
{
    private static readonly AudioFormat Mono8k = new() { SampleRate = 8000, ChannelCount = 1, SampleFormat = AudioSampleFormat.Pcm16 };
    private static readonly AudioFormat Mono16k = Mono8k with { SampleRate = 16000 };
    private static readonly AudioFormat Mono24k = Mono8k with { SampleRate = 24000 };

    [Fact]
    public void FrameViewSink_ResamplesAndKeepsFrameMetadata()
    {
        var target = new RecordingViewSink();
        var sink = new ResamplingFrameViewSink(target, 16000);
        byte[] pcm = ToBytes(AudioResamplerTests.Tone(8000, 440, 8000, 160));

        Assert.True(sink.TryWrite(new AudioFrameView(pcm, Mono8k, 160, sequenceNumber: 7, recoveryKind: AudioRecoveryKind.PacketLossConcealment)));

        Assert.Equal(1, target.Count);
        Assert.Equal(16000, target.LastFormat.SampleRate);
        Assert.Equal(320, target.LastSamples);
        Assert.Equal(7, target.LastSequence);
        Assert.Equal(AudioRecoveryKind.PacketLossConcealment, target.LastRecovery);
    }

    [Fact]
    public void FrameViewSink_RefusesAFormatChangeUntilReset()
    {
        var target = new RecordingViewSink();
        var sink = new ResamplingFrameViewSink(target, 16000);
        byte[] pcm = new byte[320];

        Assert.True(sink.TryWrite(new AudioFrameView(pcm, Mono8k, 160)));
        Assert.False(sink.TryWrite(new AudioFrameView(new byte[960], Mono24k, 480)));
        sink.Reset();
        Assert.True(sink.TryWrite(new AudioFrameView(new byte[960], Mono24k, 480)));
        Assert.Equal(2, target.Count);
    }

    [Fact]
    public void FrameViewSink_PassesFramesAtTheOutputRateThrough()
    {
        var target = new RecordingViewSink();
        var sink = new ResamplingFrameViewSink(target, 16000);

        Assert.True(sink.TryWrite(new AudioFrameView(new byte[640], Mono16k, 320)));
        Assert.Equal(320, target.LastSamples);
    }

    [Fact]
    public void FrameViewSink_DoesNotAllocateAfterWarmup()
    {
        var sink = new ResamplingFrameViewSink(new RecordingViewSink(), 48000);
        byte[] pcm = ToBytes(AudioResamplerTests.Noise(160, seed: 1));
        for (int i = 0; i < 100; i++)
        {
            Assert.True(sink.TryWrite(new AudioFrameView(pcm, Mono8k, 160)));
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
        {
            _ = sink.TryWrite(new AudioFrameView(pcm, Mono8k, 160));
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
    }

    [Fact]
    public void AudioSink_WithReusedBuffer_DoesNotAllocateAfterWarmup()
    {
        var target = new CopyingSink(Mono8k);
        var sink = new ResamplingAudioSink(target, Mono24k, reuseOutputBuffer: true);
        var frame = new AudioFrame { Data = ToBytes(AudioResamplerTests.Noise(480, seed: 2)), Format = Mono24k, SamplesPerChannel = 480 };
        for (int i = 0; i < 100; i++)
        {
            Assert.True(sink.TryWrite(frame));
        }

        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < 1000; i++)
        {
            _ = sink.TryWrite(frame);
        }

        Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - before);
        Assert.Equal(160, target.Frames[^1].SamplesPerChannel);
    }

    [Fact]
    public async Task AudioSink_RegroupsOutputIntoWholeFramesAndPadsTheLastOnComplete()
    {
        var target = new CopyingSink(Mono8k);
        var sink = new ResamplingAudioSink(target, Mono24k, outputFrameDuration: TimeSpan.FromMilliseconds(20));
        byte[] chunk = ToBytes(AudioResamplerTests.Tone(24000, 300, 9000, 768)); // 32 ms

        for (int i = 0; i < 5; i++)
        {
            await sink.WriteAsync(new AudioFrame { Data = chunk, Format = Mono24k, SamplesPerChannel = 768 });
        }

        // 160 ms in: eight 20 ms frames out, nothing waiting.
        Assert.Equal(8, target.Frames.Count);
        Assert.All(target.Frames, frame => Assert.Equal(160, frame.SamplesPerChannel));
        Assert.Equal(TimeSpan.Zero, sink.QueuedDuration);

        await sink.WriteAsync(new AudioFrame { Data = chunk, Format = Mono24k, SamplesPerChannel = 768 });
        Assert.Equal(9, target.Frames.Count);
        Assert.Equal(TimeSpan.FromMilliseconds(12), sink.QueuedDuration);

        await sink.CompleteAsync();
        Assert.True(target.Completed);
        Assert.All(target.Frames, frame => Assert.Equal(160, frame.SamplesPerChannel));
        Assert.True(target.Frames.Count >= 10);
    }

    [Fact]
    public async Task AudioSink_ClearDropsWaitingOutputAndClearsAClearableTarget()
    {
        var target = new CopyingSink(Mono8k);
        var sink = new ResamplingAudioSink(target, Mono24k, outputFrameDuration: TimeSpan.FromMilliseconds(20));
        await sink.WriteAsync(new AudioFrame { Data = new byte[768 * 2], Format = Mono24k, SamplesPerChannel = 768 });
        Assert.Equal(TimeSpan.FromMilliseconds(12), sink.QueuedDuration);

        await sink.ClearAsync();

        Assert.Equal(TimeSpan.Zero, sink.QueuedDuration);
        Assert.Equal(1, target.Clears);
    }

    [Fact]
    public async Task AudioSink_RejectsFramesInAnotherFormat()
    {
        var sink = new ResamplingAudioSink(new CopyingSink(Mono8k), Mono24k);
        var wrong = new AudioFrame { Data = new byte[320], Format = Mono8k, SamplesPerChannel = 160 };

        Assert.False(sink.TryWrite(wrong));
        AudioSinkException failure = await Assert.ThrowsAsync<AudioSinkException>(() => sink.WriteAsync(wrong).AsTask());
        Assert.Equal(AudioStreamErrorKind.FormatMismatch, failure.Kind);
        Assert.Throws<ArgumentException>(() => new ResamplingAudioSink(new CopyingSink(Mono8k), Mono24k with { ChannelCount = 2 }));
    }

    [Fact]
    public async Task AudioSource_ResamplesEveryFrameAndEndsWithTheFilterTail()
    {
        var pipe = new BoundedAudioFramePipe(Mono8k, 16);
        byte[] pcm = ToBytes(AudioResamplerTests.Tone(8000, 440, 9000, 160));
        for (int i = 0; i < 3; i++)
        {
            await pipe.WriteAsync(new AudioFrame { Data = pcm, Format = Mono8k, SamplesPerChannel = 160 });
        }

        // Completing drains, so it finishes once the frames are read.
        Task completion = pipe.CompleteAsync().AsTask();
        var source = new ResamplingAudioSource(pipe, 16000);
        Assert.Equal(16000, source.Format.SampleRate);

        var lengths = new List<int>();
        while (true)
        {
            AudioReadResult result = await source.ReadAsync();
            if (!result.HasFrame)
            {
                break;
            }

            Assert.Equal(16000, result.Frame.Format.SampleRate);
            lengths.Add(result.Frame.SamplesPerChannel);
        }

        Assert.Equal(new[] { 320, 320, 320 }, lengths.Take(3));
        await completion;
        Assert.Equal(4, lengths.Count);
        Assert.InRange(lengths[3], 150, 200);
    }

    private static byte[] ToBytes(short[] samples) => MemoryMarshal.AsBytes(samples.AsSpan()).ToArray();

    // Design V-S5 section 5.3: audio keeps its capture time through resampling and regrouping, and a regrouped frame has the
    // time of its first sample.
    [Fact]
    public void ARegroupedFrame_HasTheCaptureTimeOfItsFirstSample()
    {
        var target = new CopyingSink(Mono8k);
        var sink = new ResamplingAudioSink(target, Mono8k, outputFrameDuration: TimeSpan.FromMilliseconds(30));
        TimeSpan start = TimeSpan.FromSeconds(3);

        // 20 ms frames in, 30 ms frames out; the third input has a gap before it, as after a lost stretch, and the fifth no time.
        TimeSpan?[] times = [start, start + TimeSpan.FromMilliseconds(20), start + TimeSpan.FromMilliseconds(100), start + TimeSpan.FromMilliseconds(120), null, null];
        foreach (TimeSpan? time in times)
        {
            Assert.True(sink.TryWrite(new AudioFrame { Data = new byte[320], Format = Mono8k, SamplesPerChannel = 160, CaptureTime = time }));
        }

        Assert.Equal(
            [start, start + TimeSpan.FromMilliseconds(30), start + TimeSpan.FromMilliseconds(120), null],
            target.Frames.Select(static frame => frame.CaptureTime));
    }

    [Fact]
    public void ResampledAudio_KeepsTheCaptureTime()
    {
        var target = new CopyingSink(Mono8k);
        var sink = new ResamplingAudioSink(target, Mono24k, outputFrameDuration: TimeSpan.FromMilliseconds(20));
        TimeSpan start = TimeSpan.FromSeconds(3);
        for (int i = 0; i < 10; i++)
        {
            Assert.True(sink.TryWrite(new AudioFrame { Data = new byte[960], Format = Mono24k, SamplesPerChannel = 480, CaptureTime = start + TimeSpan.FromMilliseconds(20 * i) }));
        }

        // The filter's delay moves samples by a few milliseconds within the frames, never by a frame.
        for (int i = 0; i < target.Frames.Count; i++)
        {
            double off = (target.Frames[i].CaptureTime!.Value - start - TimeSpan.FromMilliseconds(20 * i)).TotalMilliseconds;
            Assert.InRange(off, -5, 5);
        }

        Assert.InRange(target.Frames.Count, 8, 10);
    }

    private sealed class RecordingViewSink : IAudioFrameViewSink
    {
        public int Count { get; private set; }

        public AudioFormat LastFormat { get; private set; }

        public int LastSamples { get; private set; }

        public long? LastSequence { get; private set; }

        public AudioRecoveryKind LastRecovery { get; private set; }

        public bool TryWrite(in AudioFrameView frame)
        {
            Count++;
            LastFormat = frame.Format;
            LastSamples = frame.SamplesPerChannel;
            LastSequence = frame.SequenceNumber;
            LastRecovery = frame.RecoveryKind;
            return true;
        }
    }

    /// <summary>A clearable sink that records frame shapes without keeping their memory.</summary>
    private sealed class CopyingSink(AudioFormat format) : IClearableAudioSink
    {
        public List<AudioFrame> Frames { get; } = new(2048);

        public bool Completed { get; private set; }

        public int Clears { get; private set; }

        public AudioFormat? PreferredFormat => format;

        public AudioSinkState State => AudioSinkState.Open;

        public TimeSpan QueuedDuration => TimeSpan.Zero;

        public bool TryWrite(in AudioFrame frame)
        {
            if (Frames.Count < Frames.Capacity)
            {
                Frames.Add(frame with { Data = ReadOnlyMemory<byte>.Empty });
            }
            else
            {
                Frames[^1] = frame with { Data = ReadOnlyMemory<byte>.Empty };
            }

            return true;
        }

        public ValueTask WriteAsync(AudioFrame frame, CancellationToken cancellationToken = default)
        {
            _ = TryWrite(frame);
            return ValueTask.CompletedTask;
        }

        public ValueTask FlushAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask CompleteAsync(CancellationToken cancellationToken = default)
        {
            Completed = true;
            return ValueTask.CompletedTask;
        }

        public ValueTask ClearAsync(CancellationToken cancellationToken = default)
        {
            Clears++;
            return ValueTask.CompletedTask;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
