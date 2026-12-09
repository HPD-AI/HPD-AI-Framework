#nullable enable

namespace HPD.Audio.Calls;

/// <summary>How a call knows how much of its outbound audio has played (<see cref="AudioCallPlayback.Accuracy"/>).</summary>
public enum AudioPlaybackAccuracy
{
    /// <summary>
    /// Audio counts as played once it is handed to the network: RTP calls (SIP, WebRTC) and carriers without marks. The far
    /// end's network and jitter buffer, typically 40-200 ms, are not visible, so the listener hears the audio somewhat later.
    /// </summary>
    Sent,

    /// <summary>
    /// The carrier confirms what it has played by echoing marks. <see cref="AudioCallPlayback.Played"/> lags the true
    /// position by at most about 200 ms, the interval between the marks the call places.
    /// </summary>
    CarrierConfirmed
}

/// <summary>
/// An outbound sink that tracks how much of the audio written to it has played, on its own playback timeline. A call
/// kind's outbound sink implements it, and <see cref="AudioCall"/> picks it up when the call kind attaches the sink, to
/// report <see cref="AudioCall.Playback"/>.
/// </summary>
/// <remarks>
/// <para>
/// The timeline counts only audio written to the sink and sent or confirmed; silence the sink sends on its own (idle fill)
/// does not count. Positions only grow, except that a clear moves the end of the written audio back to where the clear cut
/// it. The sink reports each change to its observer (<see cref="SetPlaybackObserver"/>): the played position as it grows,
/// the start of audio after silence, the queue draining, and every clear, from whatever path the clear arrives.
/// </para>
/// <para>
/// The sink may call the observer while holding its own lock; the observer never calls back into the sink. Reporting
/// allocates nothing.
/// </para>
/// </remarks>
public interface IAudioPlaybackTracker
{
    /// <summary>Gets how the sink knows what has played.</summary>
    AudioPlaybackAccuracy PlaybackAccuracy { get; }

    /// <summary>Reads the played position and the end of the written audio, together, on the sink's timeline.</summary>
    /// <param name="played">The audio played so far (sent or confirmed, per <see cref="PlaybackAccuracy"/>).</param>
    /// <param name="written">The end of the audio written so far; the difference is still queued.</param>
    void GetPlaybackPosition(out TimeSpan played, out TimeSpan written);

    /// <summary>
    /// Places a mark at the end of the audio written so far and returns its position. The sink reports progress to its
    /// observer when the played position reaches it: when that audio is sent, or, for a carrier, when the carrier echoes a
    /// mark sent right after it.
    /// </summary>
    TimeSpan MarkPlaybackPosition();

    /// <summary>Sets the observer that receives playback changes, or null to stop reporting. One observer at a time.</summary>
    void SetPlaybackObserver(IAudioPlaybackObserver? observer);
}

/// <summary>Receives the playback changes an <see cref="IAudioPlaybackTracker"/> reports, with positions on the sink's timeline.</summary>
public interface IAudioPlaybackObserver
{
    /// <summary>Audio began after silence, at <paramref name="position"/>.</summary>
    void OnPlaybackStarted(TimeSpan position);

    /// <summary>The played position grew to <paramref name="played"/>.</summary>
    void OnPlaybackProgress(TimeSpan played);

    /// <summary>Everything written has played, and the audio stopped, at <paramref name="position"/>.</summary>
    void OnPlaybackDrained(TimeSpan position);

    /// <summary>The queued audio was dropped: <paramref name="playedAt"/> had played and <paramref name="discarded"/> never will.</summary>
    void OnPlaybackCleared(TimeSpan playedAt, TimeSpan discarded);
}

/// <summary>What became of a playback mark (<see cref="AudioPlaybackMark.Reached"/>).</summary>
public enum AudioPlaybackMarkOutcome
{
    /// <summary>The audio before the mark played.</summary>
    Played,

    /// <summary>A clear dropped the audio before the mark, or the call's outbound path was replaced or detached first.</summary>
    Cleared,

    /// <summary>The call ended before the audio before the mark played.</summary>
    CallEnded
}

/// <summary>How a <see cref="AudioCall.PlayAsync(Primitives.IAudioSource, CancellationToken)"/> ended.</summary>
public enum AudioPlaybackOutcome
{
    /// <summary>The whole source played.</summary>
    Completed,

    /// <summary>
    /// A clear (<see cref="AudioCall.ClearOutboundAudioAsync"/>, such as a barge-in) cut the playback off; a clear while
    /// the playback is paused cuts it at the pause point.
    /// </summary>
    Cleared,

    /// <summary>The call ended while the audio played, or while it was paused (then it played up to the pause point).</summary>
    CallEnded,

    /// <summary>The caller's cancellation token stopped the playback; what was queued still plays unless cleared.</summary>
    Canceled
}

/// <summary>What a playback event reports (<see cref="AudioPlaybackEvent.Kind"/>).</summary>
public enum AudioPlaybackEventKind
{
    /// <summary>Audio began after silence.</summary>
    Started,

    /// <summary>A mark was reached: the audio before it played (<see cref="AudioPlaybackEvent.Mark"/>).</summary>
    MarkReached,

    /// <summary>A clear dropped the queued audio (<see cref="AudioPlaybackEvent.Clear"/>).</summary>
    Cleared,

    /// <summary>Everything written has played and the audio stopped.</summary>
    Drained,

    /// <summary>
    /// The outbound audio paused (<see cref="AudioCall.PauseOutboundAudioAsync"/>): the playbacks stopped and the queued
    /// audio was taken back to be sent on resume; <see cref="AudioPlaybackEvent.Position"/> is the pause point.
    /// </summary>
    Paused,

    /// <summary>The outbound audio resumed (<see cref="AudioCall.ResumeOutboundAudio"/>) from <see cref="AudioPlaybackEvent.Position"/>.</summary>
    Resumed
}

/// <summary>Where a clear cut the outbound audio off, on the playback timeline (<see cref="AudioCallPlayback.Played"/>).</summary>
/// <param name="PlayedAt">The audio that had played when the clear took effect.</param>
/// <param name="Discarded">The audio written but dropped, which the listener never hears.</param>
public readonly record struct AudioPlaybackClear(TimeSpan PlayedAt, TimeSpan Discarded);

/// <summary>Where a pause (<see cref="AudioCall.PauseOutboundAudioAsync"/>) stopped the outbound audio, on the playback timeline.</summary>
/// <param name="PausedAt">
/// The audio that had played when the pause took effect (<see cref="AudioCallPlayback.Played"/>, per the call's
/// <see cref="AudioCallPlayback.Accuracy"/>): the listener heard the playbacks up to here, and they go on from here on resume.
/// </param>
/// <param name="Held">
/// The audio the playbacks had written that had not played: taken back from the outbound path and the carrier, and sent
/// again first on resume, so none of it is lost.
/// </param>
/// <param name="Paused">
/// True when a playback was running or a pause was already in effect; false when nothing was playing, so nothing paused
/// (<see cref="PausedAt"/> is then the played position and <see cref="Held"/> is zero).
/// </param>
public readonly record struct AudioPlaybackPause(TimeSpan PausedAt, TimeSpan Held, bool Paused);

/// <summary>How far a <see cref="AudioCall.PlayAsync(Primitives.IAudioSource, CancellationToken)"/> got.</summary>
/// <param name="Played">How much of the playback's own audio played, per the call's <see cref="AudioCallPlayback.Accuracy"/>.</param>
/// <param name="Outcome">How the playback ended.</param>
public readonly record struct AudioPlaybackResult(TimeSpan Played, AudioPlaybackOutcome Outcome);

/// <summary>One playback change, read from <see cref="AudioCallPlayback.ReadEventsAsync"/>.</summary>
public readonly record struct AudioPlaybackEvent
{
    /// <summary>Gets what changed.</summary>
    public AudioPlaybackEventKind Kind { get; init; }

    /// <summary>
    /// Gets where on the playback timeline it happened: where audio started, the mark's position, where the clear cut the
    /// audio (<see cref="AudioPlaybackClear.PlayedAt"/>), where the audio drained, the pause point, or where it resumed.
    /// </summary>
    public TimeSpan Position { get; init; }

    /// <summary>Gets the mark that was reached, for <see cref="AudioPlaybackEventKind.MarkReached"/>; otherwise null.</summary>
    public AudioPlaybackMark? Mark { get; init; }

    /// <summary>Gets the cut, for <see cref="AudioPlaybackEventKind.Cleared"/>; otherwise default.</summary>
    public AudioPlaybackClear Clear { get; init; }
}

/// <summary>
/// A point in a call's outbound audio, placed by <see cref="AudioCallPlayback.Mark"/> at the end of the audio written so
/// far. <see cref="Reached"/> says when the audio before it has played, or why it never will.
/// </summary>
public sealed class AudioPlaybackMark
{
    private readonly TaskCompletionSource<AudioPlaybackMarkOutcome> reached = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal AudioPlaybackMark(string? name, TimeSpan position)
    {
        Name = name;
        Position = position;
    }

    /// <summary>Gets the name given to <see cref="AudioCallPlayback.Mark"/>, or null.</summary>
    public string? Name { get; }

    /// <summary>Gets the mark's position on the playback timeline (<see cref="AudioCallPlayback.Played"/>).</summary>
    public TimeSpan Position { get; }

    /// <summary>
    /// Gets a task that completes, in mark order, with <see cref="AudioPlaybackMarkOutcome.Played"/> once the audio before
    /// the mark has played, <see cref="AudioPlaybackMarkOutcome.Cleared"/> when a clear dropped it, or
    /// <see cref="AudioPlaybackMarkOutcome.CallEnded"/> when the call ended first. It never faults or cancels.
    /// </summary>
    public Task<AudioPlaybackMarkOutcome> Reached => reached.Task;

    internal bool Resolve(AudioPlaybackMarkOutcome outcome) => reached.TrySetResult(outcome);

    /// <summary>Returns the name and position.</summary>
    public override string ToString() => $"{Name ?? "mark"} at {Position}";
}
