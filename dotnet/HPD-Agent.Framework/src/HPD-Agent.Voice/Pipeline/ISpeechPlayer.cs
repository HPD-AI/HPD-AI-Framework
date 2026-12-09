using HPD.Audio.Calls;
using HPD.Audio.Primitives;

namespace HPD.Agent.Voice.Pipeline;

/// <summary>
/// Plays synthesized speech on the call (tracker item 5): one playback at a time, through the call's
/// <c>AudioCall.PlayAsync</c>, with the call's playback marks for what was heard.
/// </summary>
internal interface ISpeechPlayer
{
    /// <summary>
    /// Plays <paramref name="audio"/> and returns when it drained, was cleared or was cancelled.
    /// </summary>
    /// <exception cref="InvalidOperationException">Another playback is running.</exception>
    Task<AudioPlaybackResult> PlayAsync(IAsyncEnumerable<AudioFrame> audio, CancellationToken cancellationToken);

    /// <summary>Cuts the running playback and drops the call's queued audio. Ends a pause.</summary>
    ValueTask<AudioPlaybackClear> ClearAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Pauses the speech (barge-in that may be a false interruption): the running playback stops at the point the caller
    /// has heard, keeping the rest of its audio, and a playback started while paused waits. Audio keeps coming in while
    /// paused. <see cref="Resume"/> goes on from the pause point; <see cref="ClearAsync"/> drops it all.
    /// </summary>
    ValueTask<SpeechPlayerPause> PauseAsync(CancellationToken cancellationToken);

    /// <summary>Ends a pause by <see cref="PauseAsync"/>; false when none was in effect.</summary>
    bool Resume();
}

/// <summary>A pause of the speech player.</summary>
/// <param name="Played">How much of the running playback had played at the pause point; zero when none was running.</param>
/// <param name="Playing">Whether a playback was running and was paused.</param>
internal readonly record struct SpeechPlayerPause(TimeSpan Played, bool Playing);
