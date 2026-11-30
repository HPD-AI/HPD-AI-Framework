using HPD.Audio.Calls;
using HPD.Audio.Primitives;

namespace HPD.Audio.LiveKit;

/// <summary>
/// Where a LiveKit call's outbound audio goes while the room's media is down (a lost session being recovered): every frame
/// is dropped and counted, and nothing of it plays. Its playback timeline grows only in written audio, so when the call's
/// media session is attached again the call's <see cref="AudioCall.Playback"/> reports the gap's audio as cleared
/// (<see cref="AudioPlaybackClear.Discarded"/>), and marks placed during the gap resolve as
/// <see cref="AudioPlaybackMarkOutcome.Cleared"/>. Allocates nothing per frame.
/// </summary>
internal sealed class LiveKitOutboundGap : IClearableAudioSink, IAudioPlaybackTracker
{
    private readonly object gate = new();
    private IAudioPlaybackObserver? observer;
    private long writtenTicks;
    private long droppedTicks;
    private long droppedFrames;

    /// <summary>Gets the audio dropped since the gap began.</summary>
    public TimeSpan Dropped => TimeSpan.FromTicks(Interlocked.Read(ref droppedTicks));

    /// <summary>Gets the frames dropped since the gap began.</summary>
    public long DroppedFrames => Interlocked.Read(ref droppedFrames);

    public AudioFormat? PreferredFormat => null;

    public AudioSinkState State => AudioSinkState.Open;

    public TimeSpan QueuedDuration => TimeSpan.Zero;

    public AudioPlaybackAccuracy PlaybackAccuracy => AudioPlaybackAccuracy.Sent;

    public bool TryWrite(in AudioFrame frame)
    {
        long ticks = frame.Duration.Ticks;
        Interlocked.Add(ref droppedTicks, ticks);
        Interlocked.Increment(ref droppedFrames);
        lock (gate)
        {
            writtenTicks += ticks;
        }

        return true;
    }

    public ValueTask WriteAsync(AudioFrame frame, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        TryWrite(frame);
        return ValueTask.CompletedTask;
    }

    public ValueTask FlushAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

    public ValueTask CompleteAsync(CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    /// <summary>Clears: what was written during the gap is reported as discarded, and the timeline starts over at nothing played.</summary>
    public ValueTask ClearAsync(CancellationToken cancellationToken = default)
    {
        lock (gate)
        {
            long discarded = writtenTicks;
            writtenTicks = 0;
            observer?.OnPlaybackCleared(TimeSpan.Zero, TimeSpan.FromTicks(discarded));
        }

        return ValueTask.CompletedTask;
    }

    public void GetPlaybackPosition(out TimeSpan played, out TimeSpan written)
    {
        lock (gate)
        {
            played = TimeSpan.Zero;
            written = TimeSpan.FromTicks(writtenTicks);
        }
    }

    public TimeSpan MarkPlaybackPosition()
    {
        lock (gate)
        {
            return TimeSpan.FromTicks(writtenTicks);
        }
    }

    public void SetPlaybackObserver(IAudioPlaybackObserver? next)
    {
        lock (gate)
        {
            observer = next;
        }
    }
}
