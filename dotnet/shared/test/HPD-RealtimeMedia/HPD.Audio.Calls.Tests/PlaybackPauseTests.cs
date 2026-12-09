#nullable enable

using System.Runtime.InteropServices;
using HPD.Audio.Calls;
using HPD.Audio.Primitives;

namespace HPD.Audio.Calls.Tests;

/// <summary>
/// <see cref="AudioCall.PauseOutboundAudioAsync"/> and <see cref="AudioCall.ResumeOutboundAudio"/> over a sink that tracks
/// its own playback and records what the listener heard: the pause point, the held tail sent again first so nothing is
/// lost or repeated, the timeline staying continuous, and how a clear, a hang-up, a cancellation, a playback started while
/// paused, marks, the call kind's own pause and a sink without tracking behave.
/// </summary>
public sealed class PlaybackPauseTests
{
    private static readonly AudioFormat Mono8k = TestCall.Pcm8k;
    private static readonly TimeSpan Frame = TimeSpan.FromMilliseconds(20);
    private const int SamplesPerFrame = 160;

    [Fact]
    public async Task Pause_HoldsTheUnplayedTail_AndResumeSendsItFirst_SoTheListenerHearsEverySampleOnce()
    {
        var clock = new TestTimeProvider();
        await using var call = Connected(clock, out HeardSink sink);
        Task<List<AudioPlaybackEvent>> reading = ReadAllEventsAsync(call);
        await Task.Delay(20);
        short[] ramp = Ramp(30);

        Task<AudioPlaybackResult> playing = call.PlayAsync(ramp, Mono8k);
        await Wait.UntilAsync(() => sink.WrittenFrames == 5);
        sink.Play(2);

        AudioPlaybackPause pause = await call.PauseOutboundAudioAsync().AsTask().WaitAsync(Wait.Timeout);

        Assert.Equal(new AudioPlaybackPause(Frame * 2, Frame * 3, Paused: true), pause);
        Assert.True(call.Playback.IsPaused);
        Assert.Equal(Frame * 2, call.Playback.Played);
        Assert.Equal(TimeSpan.Zero, call.Playback.Queued);
        Assert.Equal(1, sink.Clears);
        Assert.False(playing.IsCompleted);

        // Paused: time passes and nothing is written.
        for (int i = 0; i < 10; i++)
        {
            clock.Advance(Frame);
        }

        await Task.Delay(50);
        Assert.Equal(5, sink.WrittenFrames);

        Assert.True(call.ResumeOutboundAudio());
        Assert.False(call.Playback.IsPaused);
        AudioPlaybackResult result = await DriveAsync(clock, sink, playing);

        Assert.Equal(new AudioPlaybackResult(Frame * 30, AudioPlaybackOutcome.Completed), result);
        Assert.Equal(ramp, sink.Heard());
        Assert.Equal(Frame * 30, call.Playback.Played);

        await call.HangUpAsync();
        List<AudioPlaybackEvent> events = await reading.WaitAsync(Wait.Timeout);
        AudioPlaybackEvent paused = Assert.Single(events, change => change.Kind == AudioPlaybackEventKind.Paused);
        AudioPlaybackEvent resumed = Assert.Single(events, change => change.Kind == AudioPlaybackEventKind.Resumed);
        Assert.Equal(Frame * 2, paused.Position);
        Assert.Equal(Frame * 2, resumed.Position);
        Assert.DoesNotContain(events, change => change.Kind == AudioPlaybackEventKind.Cleared);
    }

    [Fact]
    public async Task Pause_WithNothingPlaying_DoesNothing()
    {
        await using var call = Connected(null, out HeardSink sink);
        WriteFrames(call, 3);
        sink.Play(1);

        AudioPlaybackPause pause = await call.PauseOutboundAudioAsync();

        Assert.Equal(new AudioPlaybackPause(Frame, TimeSpan.Zero, Paused: false), pause);
        Assert.False(call.Playback.IsPaused);
        Assert.Equal(0, sink.Clears);
        Assert.False(call.ResumeOutboundAudio());
    }

    [Fact]
    public async Task Pause_IsIdempotent_AndResumeOnlyOnce()
    {
        var clock = new TestTimeProvider();
        await using var call = Connected(clock, out HeardSink sink);
        Task<AudioPlaybackResult> playing = call.PlayAsync(Ramp(30), Mono8k);
        await Wait.UntilAsync(() => sink.WrittenFrames == 5);
        sink.Play(1);

        AudioPlaybackPause first = await call.PauseOutboundAudioAsync();
        sink.Play(1);
        AudioPlaybackPause second = await call.PauseOutboundAudioAsync();

        Assert.Equal(first, second);
        Assert.Equal(new AudioPlaybackPause(Frame, Frame * 4, Paused: true), first);
        Assert.Equal(1, sink.Clears);
        Assert.True(call.ResumeOutboundAudio());
        Assert.False(call.ResumeOutboundAudio());
        Assert.Equal(new AudioPlaybackResult(Frame * 30, AudioPlaybackOutcome.Completed), await DriveAsync(clock, sink, playing));
    }

    [Fact]
    public async Task Clear_WhilePaused_EndsThePlaybackAtThePausePoint_AndDiscardsTheHeldAudio()
    {
        var clock = new TestTimeProvider();
        await using var call = Connected(clock, out HeardSink sink);
        Task<AudioPlaybackResult> playing = call.PlayAsync(Ramp(30), Mono8k);
        await Wait.UntilAsync(() => sink.WrittenFrames == 5);
        sink.Play(2);
        await call.PauseOutboundAudioAsync();

        AudioPlaybackClear cut = await call.ClearOutboundAudioAsync();
        AudioPlaybackResult result = await playing.WaitAsync(Wait.Timeout);

        Assert.Equal(new AudioPlaybackClear(Frame * 2, Frame * 3), cut);
        Assert.Equal(new AudioPlaybackResult(Frame * 2, AudioPlaybackOutcome.Cleared), result);
        Assert.False(call.Playback.IsPaused);
        Assert.False(call.ResumeOutboundAudio());
        Assert.Equal(5, sink.WrittenFrames);
        Assert.Equal(Frame * 2, call.Playback.Played);
    }

    [Fact]
    public async Task HangUp_WhilePaused_EndsThePlaybackWithThePausePointAsPlayed()
    {
        var clock = new TestTimeProvider();
        var call = Connected(clock, out HeardSink sink);
        Task<AudioPlaybackResult> playing = call.PlayAsync(Ramp(30), Mono8k);
        await Wait.UntilAsync(() => sink.WrittenFrames == 5);
        sink.Play(3);
        AudioPlaybackMark mark = call.Playback.Mark();
        await call.PauseOutboundAudioAsync();

        await call.HangUpAsync();

        Assert.Equal(new AudioPlaybackResult(Frame * 3, AudioPlaybackOutcome.CallEnded), await playing.WaitAsync(Wait.Timeout));
        Assert.Equal(AudioPlaybackMarkOutcome.CallEnded, await mark.Reached.WaitAsync(Wait.Timeout));
        Assert.Equal(new AudioPlaybackPause(Frame * 3, TimeSpan.Zero, Paused: false), await call.PauseOutboundAudioAsync());
    }

    [Fact]
    public async Task Cancel_WhilePaused_EndsThePlaybackWithThePausePointAsPlayed()
    {
        var clock = new TestTimeProvider();
        await using var call = Connected(clock, out HeardSink sink);
        using var cancel = new CancellationTokenSource();
        Task<AudioPlaybackResult> playing = call.PlayAsync(Ramp(30), Mono8k, cancel.Token);
        await Wait.UntilAsync(() => sink.WrittenFrames == 5);
        sink.Play(1);
        await call.PauseOutboundAudioAsync();

        cancel.Cancel();

        Assert.Equal(new AudioPlaybackResult(Frame, AudioPlaybackOutcome.Canceled), await playing.WaitAsync(Wait.Timeout));

        // The application's pause held only that playback; with it gone, nothing is paused.
        Assert.False(call.Playback.IsPaused);
    }

    [Fact]
    public async Task Mark_InThePausedAudio_StaysPending_AndIsReachedAfterTheResume()
    {
        var clock = new TestTimeProvider();
        await using var call = Connected(clock, out HeardSink sink);
        Task<AudioPlaybackResult> playing = call.PlayAsync(Ramp(10), Mono8k);
        await Wait.UntilAsync(() => sink.WrittenFrames == 5);
        AudioPlaybackMark mark = call.Playback.Mark("after the pause");
        Assert.Equal(Frame * 5, mark.Position);
        sink.Play(2);

        await call.PauseOutboundAudioAsync();
        await Task.Delay(30);
        Assert.False(mark.Reached.IsCompleted);

        call.ResumeOutboundAudio();
        await DriveAsync(clock, sink, playing);
        Assert.Equal(AudioPlaybackMarkOutcome.Played, await mark.Reached.WaitAsync(Wait.Timeout));
    }

    [Fact]
    public async Task PlayStartedWhilePaused_WaitsForTheResume_AndAClearEndsItAtOnce()
    {
        var clock = new TestTimeProvider();
        await using var call = Connected(clock, out HeardSink sink);
        Task<AudioPlaybackResult> first = call.PlayAsync(Ramp(30), Mono8k);
        await Wait.UntilAsync(() => sink.WrittenFrames == 5);
        await call.PauseOutboundAudioAsync();

        Task<AudioPlaybackResult> second = call.PlayAsync(Ramp(5), Mono8k);
        await Task.Delay(50);
        Assert.Equal(5, sink.WrittenFrames);
        Assert.False(second.IsCompleted);

        await call.ClearOutboundAudioAsync();
        Assert.Equal(new AudioPlaybackResult(TimeSpan.Zero, AudioPlaybackOutcome.Cleared), await first.WaitAsync(Wait.Timeout));
        Assert.Equal(new AudioPlaybackResult(TimeSpan.Zero, AudioPlaybackOutcome.Cleared), await second.WaitAsync(Wait.Timeout));
    }

    [Fact]
    public async Task CallKindPause_HoldsEvenWithNothingPlaying_AndBothPausesMustEnd()
    {
        var clock = new TestTimeProvider();
        await using var call = Connected(clock, out HeardSink sink);

        AudioPlaybackPause hold = await call.PauseForCallKindAsync();
        Assert.Equal(new AudioPlaybackPause(TimeSpan.Zero, TimeSpan.Zero, Paused: true), hold);
        Assert.True(call.Playback.IsPaused);

        short[] ramp = Ramp(12);
        Task<AudioPlaybackResult> playing = call.PlayAsync(ramp, Mono8k);
        await Task.Delay(50);
        Assert.Equal(0, sink.WrittenFrames);

        // The application pauses too (joining the pause in effect), then resumes: the call kind still holds.
        Assert.True((await call.PauseOutboundAudioAsync()).Paused);
        Assert.True(call.ResumeOutboundAudio());
        await Task.Delay(50);
        Assert.Equal(0, sink.WrittenFrames);
        Assert.True(call.Playback.IsPaused);

        Assert.True(call.ResumeForCallKind());
        Assert.Equal(new AudioPlaybackResult(Frame * 12, AudioPlaybackOutcome.Completed), await DriveAsync(clock, sink, playing));
        Assert.Equal(ramp, sink.Heard());
    }

    [Fact]
    public async Task CallKindPause_DuringAPlayback_KeepsItsTail_AndTheApplicationsResumeDoesNotEndIt()
    {
        var clock = new TestTimeProvider();
        await using var call = Connected(clock, out HeardSink sink);
        short[] ramp = Ramp(20);
        Task<AudioPlaybackResult> playing = call.PlayAsync(ramp, Mono8k);
        await Wait.UntilAsync(() => sink.WrittenFrames == 5);
        sink.Play(4);

        Assert.Equal(new AudioPlaybackPause(Frame * 4, Frame, Paused: true), await call.PauseForCallKindAsync());
        Assert.False(call.ResumeOutboundAudio());
        Assert.True(call.Playback.IsPaused);

        call.ResumeForCallKind();
        Assert.Equal(new AudioPlaybackResult(Frame * 20, AudioPlaybackOutcome.Completed), await DriveAsync(clock, sink, playing));
        Assert.Equal(ramp, sink.Heard());
    }

    [Fact]
    public async Task Pause_DuringTheFinalDrain_HoldsTheQueuedEnd_AndCompletesAfterTheResume()
    {
        var clock = new TestTimeProvider();
        await using var call = Connected(clock, out HeardSink sink);
        sink.HoldFlush = true;
        short[] ramp = Ramp(3);
        Task<AudioPlaybackResult> playing = call.PlayAsync(ramp, Mono8k);
        await Wait.UntilAsync(() => sink.WrittenFrames == 3 && sink.Flushing);
        sink.Play(1);

        Assert.Equal(new AudioPlaybackPause(Frame, Frame * 2, Paused: true), await call.PauseOutboundAudioAsync());
        sink.HoldFlush = false;
        call.ResumeOutboundAudio();

        Assert.Equal(new AudioPlaybackResult(Frame * 3, AudioPlaybackOutcome.Completed), await DriveAsync(clock, sink, playing));
        Assert.Equal(ramp, sink.Heard());
    }

    [Fact]
    public async Task Pause_OnASinkWithoutTracking_DoesNotClear_AndFallsAfterWhatWasHandedOver()
    {
        var clock = new TestTimeProvider();
        await using var call = new TestCall("untracked", clock: clock);
        var target = new RecordingClearableSink(Mono8k, clock);
        call.AttachOutboundTarget(target);
        call.Connect();
        Task<AudioPlaybackResult> playing = call.PlayAsync(Ramp(30), Mono8k);
        await Wait.UntilAsync(() => target.Count == 5);

        AudioPlaybackPause pause = await call.PauseOutboundAudioAsync();

        Assert.Equal(new AudioPlaybackPause(Frame * 5, TimeSpan.Zero, Paused: true), pause);
        Assert.Equal(0, target.Clears);
        await call.ClearOutboundAudioAsync();
        Assert.Equal(AudioPlaybackOutcome.Cleared, (await playing.WaitAsync(Wait.Timeout)).Outcome);
    }

    private static TestCall Connected(TimeProvider? clock, out HeardSink sink)
    {
        var call = new TestCall("pause", clock: clock);
        sink = new HeardSink(Mono8k);
        call.AttachOutboundTarget(sink);
        call.Connect();
        return call;
    }

    // Plays everything queued and moves the clock a frame at a time until the playback ends.
    private static async Task<AudioPlaybackResult> DriveAsync(TestTimeProvider clock, HeardSink sink, Task<AudioPlaybackResult> playing)
    {
        using var timeout = new CancellationTokenSource(Wait.Timeout);
        while (!playing.IsCompleted)
        {
            sink.PlayAll();
            clock.Advance(Frame);
            await Task.Delay(2, timeout.Token);
        }

        return await playing;
    }

    // A ramp no frame repeats: sample n is n + 1.
    private static short[] Ramp(int frames)
    {
        short[] samples = new short[frames * SamplesPerFrame];
        for (int i = 0; i < samples.Length; i++)
        {
            samples[i] = (short)(i + 1);
        }

        return samples;
    }

    private static void WriteFrames(AudioCall call, int frames)
    {
        for (int i = 0; i < frames; i++)
        {
            Assert.True(call.OutboundAudio.TryWrite(new AudioFrame { Data = new byte[320], Format = Mono8k, SamplesPerChannel = 160 }));
        }
    }

    private static async Task<List<AudioPlaybackEvent>> ReadAllEventsAsync(AudioCall call)
    {
        var events = new List<AudioPlaybackEvent>();
        await foreach (AudioPlaybackEvent change in call.Playback.ReadEventsAsync())
        {
            events.Add(change);
        }

        return events;
    }

    /// <summary>
    /// A tracking sink that keeps what it is given: frames queue until <see cref="Play"/> moves them to what the listener
    /// heard, and a clear drops the queue, reporting the cut.
    /// </summary>
    private sealed class HeardSink(AudioFormat format) : IClearableAudioSink, IAudioPlaybackTracker
    {
        private readonly object gate = new();
        private readonly Queue<byte[]> queue = new();
        private readonly List<byte[]> heard = [];
        private IAudioPlaybackObserver? observer;
        private long played;
        private long written;
        private int writtenFrames;
        private volatile bool flushing;

        public int Clears { get; private set; }

        public int WrittenFrames => Volatile.Read(ref writtenFrames);

        /// <summary>Gets or sets whether a flush waits (until cancelled) instead of playing what is queued.</summary>
        public bool HoldFlush { get; set; }

        public bool Flushing => flushing;

        public AudioFormat? PreferredFormat => format;

        public AudioSinkState State => AudioSinkState.Open;

        public AudioPlaybackAccuracy PlaybackAccuracy => AudioPlaybackAccuracy.Sent;

        public TimeSpan QueuedDuration
        {
            get
            {
                lock (gate)
                {
                    return TimeSpan.FromTicks(written - played);
                }
            }
        }

        public short[] Heard()
        {
            lock (gate)
            {
                return [.. heard.SelectMany(frame => MemoryMarshal.Cast<byte, short>(frame).ToArray())];
            }
        }

        public void Play(int frames)
        {
            lock (gate)
            {
                for (int i = 0; i < frames && queue.Count > 0; i++)
                {
                    heard.Add(queue.Dequeue());
                    played += Frame.Ticks;
                }

                observer?.OnPlaybackProgress(TimeSpan.FromTicks(played));
            }
        }

        public void PlayAll() => Play(int.MaxValue);

        public void GetPlaybackPosition(out TimeSpan playedPosition, out TimeSpan writtenPosition)
        {
            lock (gate)
            {
                playedPosition = TimeSpan.FromTicks(played);
                writtenPosition = TimeSpan.FromTicks(written);
            }
        }

        public TimeSpan MarkPlaybackPosition()
        {
            lock (gate)
            {
                return TimeSpan.FromTicks(written);
            }
        }

        public void SetPlaybackObserver(IAudioPlaybackObserver? next)
        {
            lock (gate)
            {
                observer = next;
            }
        }

        public bool TryWrite(in AudioFrame frame)
        {
            lock (gate)
            {
                queue.Enqueue(frame.Data.ToArray());
                written += frame.Duration.Ticks;
                writtenFrames++;
            }

            return true;
        }

        public ValueTask WriteAsync(AudioFrame frame, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            TryWrite(frame);
            return ValueTask.CompletedTask;
        }

        public ValueTask ClearAsync(CancellationToken cancellationToken = default)
        {
            lock (gate)
            {
                Clears++;
                long discarded = written - played;
                queue.Clear();
                written = played;
                observer?.OnPlaybackCleared(TimeSpan.FromTicks(played), TimeSpan.FromTicks(discarded));
            }

            return ValueTask.CompletedTask;
        }

        public async ValueTask FlushAsync(CancellationToken cancellationToken = default)
        {
            flushing = true;
            try
            {
                while (HoldFlush)
                {
                    await Task.Delay(2, cancellationToken);
                }

                PlayAll();
            }
            finally
            {
                flushing = false;
            }
        }

        public ValueTask CompleteAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
