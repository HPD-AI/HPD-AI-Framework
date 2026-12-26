#nullable enable

using System.Runtime.CompilerServices;
using HPD.Calls;
using HPD.Audio.Primitives;
using HPD.Video.Primitives;

namespace HPD.Calls.Tests;

[CollectionDefinition(nameof(PlaybackAllocationTests), DisableParallelization = true)]
public sealed class PlaybackAllocationCollection;

[Collection(nameof(PlaybackAllocationTests))]
public sealed class PlaybackAllocationTests
{
    private static readonly TimeSpan Frame = TimeSpan.FromMilliseconds(20);

    [Theory]
    [InlineData(8000, 1, false)]
    [InlineData(48000, 2, false)]
    [InlineData(8000, 1, true)]
    public async Task Play_SteadyState_AllocatesNothingPerFrame(int sourceRate, int sourceChannels, bool tracking)
    {
        var clock = new TestTimeProvider();
        await using var call = new TestCall("alloc", clock: clock);
        CountingSink target = tracking ? new TrackingCountingSink(TestCall.Pcm8k) : new CountingSink(TestCall.Pcm8k);
        call.AttachOutboundTarget(target);
        call.Connect();

        // A playback-event reader: the timeline advances every frame, yet no event is published per frame.
        int events = 0;
        Task reading = Task.Run(async () =>
        {
            await foreach (AudioPlaybackEvent _ in call.Audio.Playback.ReadEventsAsync())
            {
                Interlocked.Increment(ref events);
            }
        });
        var format = new AudioFormat { SampleFormat = AudioSampleFormat.Pcm16, SampleRate = sourceRate, ChannelCount = sourceChannels };
        await using var source = new CallAudioTests.ReusingSource(format, frames: int.MaxValue);

        Task<AudioPlaybackResult> playing = call.Audio.PlayAsync(source);
        await AdvanceFramesAsync(clock, target, 100);

        // Playback runs on pool threads, so only the process-wide counter sees it, and that counter also sees whatever
        // else the test host does meanwhile: its own threads allocate tens of kilobytes at a time while they report
        // results, and the runtime now and then does the same. Such a burst falls into one window; a playback that
        // allocates per frame shows in every one. So the smallest of several windows is judged.
        const int Frames = 500;
        long allocated = long.MaxValue;
        for (int window = 0; window < 5; window++)
        {
            long before = GC.GetTotalAllocatedBytes(precise: true);
            await AdvanceFramesAsync(clock, target, Frames);
            allocated = Math.Min(allocated, GC.GetTotalAllocatedBytes(precise: true) - before);
        }

        await call.HangUpAsync();
        Assert.Equal(AudioPlaybackOutcome.CallEnded, (await playing.WaitAsync(Wait.Timeout)).Outcome);
        await reading.WaitAsync(Wait.Timeout);
        Assert.True(Volatile.Read(ref events) <= 1, $"{events} playback events for {target.Count} frames.");
        Assert.Equal(TimeSpan.FromMilliseconds(20) * target.Count, call.Audio.Playback.Played);

        // Whatever the runtime itself allocates in the window (timer and thread-pool bookkeeping) stays far below a frame of audio.
        Assert.True(allocated / Frames < 64, $"Playback allocated at least {allocated} bytes over {Frames} frames, in every window.");
    }

    /// <summary>
    /// The same with a picture: a renderer faster than real time waits in <see cref="BoundedVideoFramePipe.WriteAsync"/> for
    /// every frame, and one frame leaves with each frame of audio.
    /// </summary>
    [Fact]
    public async Task PlayWithAPicture_SteadyState_AllocatesNothingPerFrame()
    {
        var clock = new TestTimeProvider();
        await using var call = new TestCall("alloc", clock: clock);
        var picture = new CountingPicture();
        var taken = new StrongBox<int>();
        CallVideoRoute route = call.SupportCamera();
        route.SetState(new CallVideoState { CanSend = true });
        route.AttachSender(picture, static () => { });
        var target = new TrackingCountingSink(TestCall.Pcm8k);
        call.AttachOutboundTarget(target);
        call.Connect();
        await using var source = new CallAudioTests.ReusingSource(TestCall.Pcm8k, frames: int.MaxValue);
        using var pool = new RecyclingVideoFramePool();
        await using var rendered = new BoundedVideoFramePipe(2);
        var format = new VideoFrameFormat { PixelFormat = VideoPixelFormat.I420, Width = 64, Height = 48 };
        Task rendering = Task.Run(async () =>
        {
            for (int i = 0; ; i++)
            {
                OwnedVideoFrame frame = pool.Rent(format);
                var timed = new OwnedVideoFrame { Frame = frame.Frame with { CaptureTime = Frame * i }, Lease = frame.Lease };
                if (!await rendered.WriteAsync(timed))
                {
                    timed.Dispose();
                    return;
                }

                Interlocked.Increment(ref taken.Value);
            }
        });

        Task<AudioPlaybackResult> playing = call.PlayAsync(source, rendered);
        await AdvanceBothAsync(clock, target, taken, 100);

        const int Frames = 500;
        long allocated = long.MaxValue;
        for (int window = 0; window < 5; window++)
        {
            long before = GC.GetTotalAllocatedBytes(precise: true);
            await AdvanceBothAsync(clock, target, taken, Frames);
            allocated = Math.Min(allocated, GC.GetTotalAllocatedBytes(precise: true) - before);
        }

        // The measured path is the one that sends: a stalled machine may skip a late frame, not most of them.
        Assert.True(picture.Count > Frames * 4, $"{picture.Count} frames left.");

        await call.HangUpAsync();
        Assert.Equal(AudioPlaybackOutcome.CallEnded, (await playing.WaitAsync(Wait.Timeout)).Outcome);
        rendered.Complete();
        await rendering.WaitAsync(Wait.Timeout);
        Assert.True(allocated / Frames < 64, $"Playback allocated at least {allocated} bytes over {Frames} frames, in every window.");
    }

    // One frame of audio and one of video per step, allocating nothing on the test thread. A frame the playback took from the
    // renderer was sent or, late on a stalled machine, skipped; either way the picture kept up.
    private static Task AdvanceBothAsync(TestTimeProvider clock, CountingSink target, StrongBox<int> taken, int frames)
    {
        WaitForCount(target, 1);
        int start = target.Count;
        int before = Volatile.Read(ref taken.Value);
        for (int i = 1; i <= frames; i++)
        {
            clock.Advance(Frame);
            WaitForCount(target, start + i);
            long deadline = Environment.TickCount64 + (long)Wait.Timeout.TotalMilliseconds;
            var spinner = new SpinWait();

            // The picture may look before the audio's write of the same step, and then follows with the next.
            while (Volatile.Read(ref taken.Value) < before + i - 1)
            {
                if (Environment.TickCount64 > deadline)
                {
                    throw new TimeoutException("The picture did not keep up.");
                }

                spinner.SpinOnce();
            }
        }

        return Task.CompletedTask;
    }

    private sealed class CountingPicture : IVideoSink
    {
        private int count;

        public int Count => Volatile.Read(ref count);

        public bool TryWrite(in VideoFrame frame) => true;

        public bool TryWrite(in OwnedVideoFrame frame)
        {
            frame.Dispose();
            Interlocked.Increment(ref count);
            return true;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    // Allocation-free on the test thread: no closures, no awaits, inside the measured window.
    private static Task AdvanceFramesAsync(TestTimeProvider clock, CountingSink target, int frames)
    {
        WaitForCount(target, 1);
        int start = target.Count;
        for (int i = 1; i <= frames; i++)
        {
            clock.Advance(Frame);
            WaitForCount(target, start + i);
        }

        return Task.CompletedTask;
    }

    private static void WaitForCount(CountingSink target, int count)
    {
        long deadline = Environment.TickCount64 + (long)Wait.Timeout.TotalMilliseconds;
        var spinner = new SpinWait();
        while (target.Count < count)
        {
            if (Environment.TickCount64 > deadline)
            {
                throw new TimeoutException("Playback did not keep up.");
            }

            spinner.SpinOnce();
        }
    }

    /// <summary>Counts frames; it tracks no playback, so the call counts what it hands over (on the call's clock).</summary>
    private class CountingSink(AudioFormat format) : IClearableAudioSink
    {
        private int count;

        public int Count => Volatile.Read(ref count);

        public AudioFormat? PreferredFormat => format;

        public AudioSinkState State => AudioSinkState.Open;

        public TimeSpan QueuedDuration => TimeSpan.Zero;

        public bool TryWrite(in AudioFrame frame)
        {
            Interlocked.Increment(ref count);
            return true;
        }

        public ValueTask WriteAsync(AudioFrame frame, CancellationToken cancellationToken = default)
        {
            OnWritten(Interlocked.Increment(ref count));
            return ValueTask.CompletedTask;
        }

        protected virtual void OnWritten(int written)
        {
        }

        public ValueTask ClearAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask FlushAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask CompleteAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>Counts frames and tracks playback, reporting each frame played as it arrives, as an RTP sink reports each packet sent.</summary>
    private sealed class TrackingCountingSink(AudioFormat format) : CountingSink(format), IAudioPlaybackTracker
    {
        private IAudioPlaybackObserver? observer;

        public AudioPlaybackAccuracy PlaybackAccuracy => AudioPlaybackAccuracy.Sent;

        public void GetPlaybackPosition(out TimeSpan played, out TimeSpan written) =>
            played = written = TimeSpan.FromMilliseconds(20) * Count;

        public TimeSpan MarkPlaybackPosition() => TimeSpan.FromMilliseconds(20) * Count;

        public void SetPlaybackObserver(IAudioPlaybackObserver? next) => Volatile.Write(ref observer, next);

        protected override void OnWritten(int written)
        {
            IAudioPlaybackObserver? current = Volatile.Read(ref observer);
            if (written == 1)
            {
                current?.OnPlaybackStarted(TimeSpan.Zero);
            }

            current?.OnPlaybackProgress(TimeSpan.FromMilliseconds(20) * written);
        }
    }
}
