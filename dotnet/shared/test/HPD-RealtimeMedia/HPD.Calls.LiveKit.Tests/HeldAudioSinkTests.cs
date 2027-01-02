#nullable enable

using HPD.Audio.Primitives;
using HPD.Calls.Rtp;

namespace HPD.Calls.LiveKit.Tests;

// What holds an audio's frames until there is a track to send them on (design V-S8 section 3.3).
public sealed class HeldAudioSinkTests
{
    private static readonly AudioFormat Format = new() { SampleFormat = AudioSampleFormat.Pcm16, SampleRate = 48000, ChannelCount = 2 };
    private static readonly TimeSpan Frame = TimeSpan.FromMilliseconds(20);

    [Fact]
    public async Task WhatIsHeld_CountsAsWrittenAndNotPlayed_AndGoesInOrderToTheSinkThatComes()
    {
        int announced = 0;
        var held = new HeldAudioSink(Format, TimeSpan.FromMilliseconds(60), () => announced++);
        for (byte frame = 1; frame <= 3; frame++)
        {
            Assert.True(held.TryWrite(Numbered(frame)));
        }

        Assert.False(held.TryWrite(Numbered(4)));
        Task waiting = held.WriteAsync(Numbered(4)).AsTask();
        Task flushing = held.FlushAsync().AsTask();
        Assert.False(waiting.IsCompleted);
        Assert.False(flushing.IsCompleted);
        Assert.Equal(1, announced);
        held.GetPlaybackPosition(out TimeSpan played, out TimeSpan written);
        Assert.Equal((TimeSpan.Zero, 3 * Frame), (played, written));
        Assert.Equal(3 * Frame, held.QueuedDuration);
        Assert.Equal(3 * Frame, held.MarkPlaybackPosition());

        var target = new Taken();
        held.Release(target, target);
        await waiting.WaitAsync(CallsHarness.Timeout);
        await flushing.WaitAsync(CallsHarness.Timeout);
        Assert.True(held.TryWrite(Numbered(5)));
        Assert.Equal([1, 2, 3, 4, 5], target.Frames);
        held.GetPlaybackPosition(out _, out written);
        Assert.Equal(5 * Frame, written);
        Assert.Equal(1, announced);
    }

    [Fact]
    public async Task Cleared_WhatIsHeldIsGone_AndTheObserverHearsIt()
    {
        var held = new HeldAudioSink(Format, TimeSpan.FromSeconds(1), static () => { });
        var observer = new Observed();
        held.SetPlaybackObserver(observer);
        held.TryWrite(Numbered(1));
        held.TryWrite(Numbered(2));

        await held.ClearAsync();

        Assert.Equal((TimeSpan.Zero, 2 * Frame), observer.Cleared);
        var target = new Taken();
        held.Release(target, target);
        Assert.Empty(target.Frames);
        Assert.Same(observer, target.Observer);
    }

    [Fact]
    public async Task Abandoned_ItTakesNothingMore_AndNobodyIsLeftWaiting()
    {
        var held = new HeldAudioSink(Format, Frame, static () => { });
        held.TryWrite(Numbered(1));
        Task waiting = held.WriteAsync(Numbered(2)).AsTask();

        held.Abandon();

        await waiting.WaitAsync(CallsHarness.Timeout);
        Assert.False(held.TryWrite(Numbered(3)));
        Assert.Equal(AudioSinkState.Completed, held.State);
        var target = new Taken();
        held.Release(target, target);
        Assert.Empty(target.Frames);
    }

    private static AudioFrame Numbered(byte number)
    {
        byte[] pcm = new byte[960 * 4];
        pcm[0] = number;
        return new AudioFrame { Data = pcm, Format = Format, SamplesPerChannel = 960 };
    }

    private sealed class Observed : IAudioPlaybackObserver
    {
        public (TimeSpan PlayedAt, TimeSpan Discarded) Cleared { get; private set; }

        public void OnPlaybackStarted(TimeSpan playedAt)
        {
        }

        public void OnPlaybackProgress(TimeSpan played)
        {
        }

        public void OnPlaybackDrained(TimeSpan playedAt)
        {
        }

        public void OnPlaybackCleared(TimeSpan playedAt, TimeSpan discarded) => Cleared = (playedAt, discarded);
    }

    private sealed class Taken : IAudioSink, IAudioPlaybackTracker
    {
        private TimeSpan written;

        public List<int> Frames { get; } = [];

        public IAudioPlaybackObserver? Observer { get; private set; }

        public AudioFormat? PreferredFormat => Format;

        public AudioSinkState State => AudioSinkState.Open;

        public AudioPlaybackAccuracy PlaybackAccuracy => AudioPlaybackAccuracy.Sent;

        public bool TryWrite(in AudioFrame frame)
        {
            Frames.Add(frame.Data.Span[0]);
            written += frame.Duration;
            return true;
        }

        public ValueTask WriteAsync(AudioFrame frame, CancellationToken cancellationToken = default)
        {
            TryWrite(frame);
            return ValueTask.CompletedTask;
        }

        public ValueTask FlushAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask CompleteAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public void GetPlaybackPosition(out TimeSpan played, out TimeSpan total)
        {
            played = TimeSpan.Zero;
            total = written;
        }

        public TimeSpan MarkPlaybackPosition() => written;

        public void SetPlaybackObserver(IAudioPlaybackObserver? observer) => Observer = observer;
    }
}
