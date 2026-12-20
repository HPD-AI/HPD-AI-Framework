using System.Runtime.CompilerServices;
using HPD.Agent.Voice.Pipeline;
using HPD.Agent.Voice.Pipeline.Inbound;
using HPD.Audio.Primitives;

namespace HPD.Agent.Voice.Tests;

/// <summary>The call's single inbound reader: one copy per frame, fanned out, resampled to 16 kHz mono, pooled buffers returned.</summary>
public sealed class InboundAudioPumpTests
{
    private const int FrameSamples = 320; // 20 ms at 16 kHz

    // Yields frames that all share one buffer, overwritten before each frame: a frame is valid only until the next MoveNext.
    private static async IAsyncEnumerable<AudioFrame> ReusedBuffer(
        int frames,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var buffer = new byte[FrameSamples * 2];
        for (var i = 0; i < frames; i++)
        {
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            Array.Fill(buffer, (byte)(i + 1));
            yield return new AudioFrame { Data = buffer, Format = TestAudio.Format(16_000, 1), SamplesPerChannel = FrameSamples };
        }
        Array.Fill(buffer, (byte)0xEE);
    }

    private static async Task<List<(byte Value, TimeSpan Position, int Samples)>> ReadAllAsync(
        System.Threading.Channels.ChannelReader<InboundAudioFrame> reader)
    {
        var frames = new List<(byte, TimeSpan, int)>();
        await foreach (var frame in reader.ReadAllAsync())
        {
            Assert.True(frame.Pcm.Span.ToArray().All(b => b == frame.Pcm.Span[0]), "the frame's bytes are one frame's");
            frames.Add((frame.Pcm.Span[0], frame.Position, frame.SamplesPerChannel));
        }
        return frames;
    }

    [Fact]
    public async Task EachFrame_IsCopiedOnce_AndEverySubscriberGetsEveryFrame()
    {
        var pool = new CountingPool();
        await using var pump = new InboundAudioPump(ct => ReusedBuffer(5, ct), pool: pool);
        var stt = pump.Subscribe("stt", 10);
        var turn = pump.Subscribe("turn", 10);

        await pump.RunAsync(CancellationToken.None);

        Assert.Equal(5, pool.Rented); // one copy per frame, shared by both consumers
        foreach (var reader in new[] { stt, turn })
        {
            var frames = await ReadAllAsync(reader);
            Assert.Equal([1, 2, 3, 4, 5], frames.Select(f => (int)f.Value));
            Assert.Equal(
                Enumerable.Range(0, 5).Select(i => TimeSpan.FromMilliseconds(20 * i)),
                frames.Select(f => f.Position));
            Assert.All(frames, f => Assert.Equal(FrameSamples, f.Samples));
        }
        Assert.Equal(5, pool.Returned);
    }

    [Fact]
    public async Task FullBuffer_DropsTheOldestFrame_ForThatSubscriberOnly()
    {
        var pool = new CountingPool();
        await using var pump = new InboundAudioPump(ct => ReusedBuffer(6, ct), pool: pool);
        var slow = pump.Subscribe("slow", 2);
        var fast = pump.Subscribe("fast", 10);

        await pump.RunAsync(CancellationToken.None);

        Assert.Equal([5, 6], (await ReadAllAsync(slow)).Select(f => (int)f.Value));
        Assert.Equal([1, 2, 3, 4, 5, 6], (await ReadAllAsync(fast)).Select(f => (int)f.Value));
        Assert.Equal(4, pump.Dropped["slow"]);
        Assert.Equal(0, pump.Dropped["fast"]);
        Assert.Equal(pool.Rented, pool.Returned);
    }

    [Fact]
    public async Task AFrame_StaysValidUntilTheSubscriberReadsTheNext()
    {
        var pool = new CountingPool();
        await using var pump = new InboundAudioPump(ct => ReusedBuffer(3, ct), pool: pool);
        var reader = pump.Subscribe("stt", 10);
        await pump.RunAsync(CancellationToken.None);

        Assert.True(reader.TryRead(out var first));
        Assert.Equal(0, pool.Returned);
        Assert.True(reader.TryRead(out _));
        Assert.Equal(1, pool.Returned); // reading the second let go of the first
        Assert.Equal(1, first.Pcm.Span[0]);
        Assert.True(reader.TryRead(out _));
        Assert.False(reader.TryRead(out _));
        Assert.Equal(3, pool.Returned);
        Assert.True(reader.Completion.IsCompletedSuccessfully);
    }

    [Fact]
    public async Task Dispose_ReturnsFramesNobodyRead()
    {
        var pool = new CountingPool();
        var pump = new InboundAudioPump(ct => ReusedBuffer(4, ct), pool: pool);
        pump.Subscribe("recorder", 10);

        await pump.RunAsync(CancellationToken.None);
        Assert.Equal(0, pool.Returned);
        await pump.DisposeAsync();

        Assert.Equal(4, pool.Returned);
    }

    [Fact]
    public async Task Stereo48k_IsResampledTo16kMono()
    {
        const int inputSamples = 960; // 20 ms at 48 kHz
        async IAsyncEnumerable<AudioFrame> Source([EnumeratorCancellation] CancellationToken ct = default)
        {
            for (var i = 0; i < 25; i++)
            {
                await Task.Yield();
                yield return new AudioFrame
                {
                    Data = TestAudio.Sine(48_000, 2, inputSamples, 440, 0.5, offset: (long)i * inputSamples),
                    Format = TestAudio.Format(48_000, 2),
                    SamplesPerChannel = inputSamples
                };
            }
        }

        await using var pump = new InboundAudioPump(Source);
        var reader = pump.Subscribe("vad", 100);
        await pump.RunAsync(CancellationToken.None);

        var total = 0;
        var position = TimeSpan.Zero;
        var rms = new List<double>();
        await foreach (var frame in reader.ReadAllAsync())
        {
            Assert.Equal(16_000, frame.Format.SampleRate);
            Assert.Equal(1, frame.Format.ChannelCount);
            Assert.Equal(AudioSampleFormat.Pcm16, frame.Format.SampleFormat);
            Assert.Equal(position, frame.Position);
            Assert.Equal(frame.SamplesPerChannel * 2, frame.Pcm.Length);
            position += frame.Duration;
            total += frame.SamplesPerChannel;
            rms.Add(TestAudio.Rms(frame.Pcm.Span));
        }

        Assert.Equal(25 * 320, total); // 500 ms in, 500 ms out
        // A 440 Hz sine at half scale keeps its level (0.5 / sqrt 2), once the filter has filled.
        Assert.All(rms.Skip(2), level => Assert.InRange(level, 0.33, 0.38));
    }

    [Fact]
    public async Task Telephone8k_IsUpsampledTo16k()
    {
        async IAsyncEnumerable<AudioFrame> Source([EnumeratorCancellation] CancellationToken ct = default)
        {
            for (var i = 0; i < 10; i++)
            {
                await Task.Yield();
                yield return new AudioFrame
                {
                    Data = TestAudio.Sine(8_000, 1, 160, 300, 0.5, offset: i * 160L),
                    Format = TestAudio.Format(8_000, 1),
                    SamplesPerChannel = 160
                };
            }
        }

        await using var pump = new InboundAudioPump(Source);
        var reader = pump.Subscribe("stt", 100);
        await pump.RunAsync(CancellationToken.None);

        var frames = new List<InboundAudioFrame>();
        while (reader.TryRead(out var frame))
        {
            Assert.Equal(16_000, frame.Format.SampleRate);
            frames.Add(frame);
        }
        Assert.Equal(10 * 320, frames.Sum(f => f.SamplesPerChannel));
        Assert.Equal(TimeSpan.FromMilliseconds(180), frames[^1].Position);
    }

    [Fact]
    public async Task Cancellation_CompletesEveryReader_AndASecondRunIsRefused()
    {
        using var stop = new CancellationTokenSource();
        async IAsyncEnumerable<AudioFrame> Endless([EnumeratorCancellation] CancellationToken ct = default)
        {
            var buffer = new byte[FrameSamples * 2];
            while (true)
            {
                await Task.Delay(1, ct);
                yield return new AudioFrame { Data = buffer, Format = TestAudio.Format(16_000, 1), SamplesPerChannel = FrameSamples };
            }
        }

        await using var pump = new InboundAudioPump(Endless);
        var reader = pump.Subscribe("stt", 4);
        var running = pump.RunAsync(stop.Token);
        await reader.WaitToReadAsync();
        await stop.CancelAsync();
        await running.WaitAsync(VoiceTestRuntime.Wait);

        while (reader.TryRead(out _)) { }
        await reader.Completion.WaitAsync(VoiceTestRuntime.Wait);
        await Assert.ThrowsAsync<InvalidOperationException>(() => pump.RunAsync(CancellationToken.None));
        var late = pump.Subscribe("late", 4);
        Assert.True(late.Completion.IsCompleted);
    }

    [Fact]
    public async Task ACallsInboundAudio_IsReadThroughTheCall()
    {
        var call = new FeedingCall();
        await using var pump = new InboundAudioPump(call);
        var reader = pump.Subscribe("stt", 10);
        var running = pump.RunAsync(CancellationToken.None);

        call.Feed(TestAudio.Sine(16_000, 1, FrameSamples, 440, 0.25));
        Assert.True(await reader.WaitToReadAsync().AsTask().WaitAsync(VoiceTestRuntime.Wait));
        Assert.True(reader.TryRead(out var frame));
        Assert.Equal(FrameSamples, frame.SamplesPerChannel);

        await call.HangUpAsync();
        await running.WaitAsync(VoiceTestRuntime.Wait);
    }

    /// <summary>A connected call whose inbound audio the test writes.</summary>
    private sealed class FeedingCall : HPD.Calls.Call
    {
        public FeedingCall()
            : base(
                "call-" + Guid.NewGuid().ToString("N"),
                HPD.Calls.CallDirection.Inbound,
                new HPD.Calls.CallIdentity("test", new HPD.Calls.CallParty { Number = "+1" }, new HPD.Calls.CallParty { Number = "+2" }),
                new FeedingOptions())
        {
            CreateAudioEndpoints(TestAudio.Format(16_000, 1), canReceive: true, canSend: true);
            SetConnected();
        }

        public override HPD.Calls.CallStatistics Statistics => new(null);

        protected override HPD.Calls.AudioStatistics ReadAudioStatistics() => new(0, 0, 0, null, null);

        public void Feed(byte[] pcm) =>
            Assert.True(InboundFrameSink!.TryWrite(new AudioFrameView(pcm, TestAudio.Format(16_000, 1), pcm.Length / 2)));

        protected override ValueTask OnClosingAsync() => ValueTask.CompletedTask;

        private sealed record FeedingOptions : HPD.Calls.CallOptions;
    }
    [Fact]
    public async Task Pause_StopsReadingTheCall_UntilResume_AndTheConsumersStayOpen()
    {
        // The call's frames, read by whoever reads the call: the pump, or a bridge while the pump is paused.
        var call = System.Threading.Channels.Channel.CreateUnbounded<byte>();
        var readers = 0;
        async IAsyncEnumerable<AudioFrame> Source([EnumeratorCancellation] CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref readers);
            await foreach (var value in call.Reader.ReadAllAsync(cancellationToken))
            {
                var data = new byte[FrameSamples * 2];
                Array.Fill(data, value);
                yield return new AudioFrame { Data = data, Format = TestAudio.Format(16_000, 1), SamplesPerChannel = FrameSamples };
            }
        }

        await using var pump = new InboundAudioPump(Source);
        var stt = pump.Subscribe("stt", 10);
        using var stop = new CancellationTokenSource();
        var running = pump.RunAsync(stop.Token);

        call.Writer.TryWrite(1);
        Assert.True(await stt.WaitToReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.True(stt.TryRead(out var first));
        Assert.Equal(1, first.Pcm.Span[0]);

        await pump.PauseAsync(CancellationToken.None).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        call.Writer.TryWrite(2); // taken by someone else: the pump does not read it
        Assert.True(call.Reader.TryRead(out var taken));
        Assert.Equal(2, taken);
        Assert.False(stt.Completion.IsCompleted, "the consumers stay open while paused");

        pump.Resume();
        call.Writer.TryWrite(3);
        Assert.True(await stt.WaitToReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.True(stt.TryRead(out var third));
        Assert.Equal(3, third.Pcm.Span[0]);
        Assert.Equal(TimeSpan.FromMilliseconds(20), third.Position);
        Assert.Equal(2, readers);

        await stop.CancelAsync();
        await running.WaitAsync(TimeSpan.FromSeconds(10));
    }
}
