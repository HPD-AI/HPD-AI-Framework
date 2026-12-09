using HPD.Agent.Channels;

namespace HPD.Agent.Voice.Pipeline;

/// <summary>
/// Speaks the conversation's output on the call (tracker item 5): text cases of <see cref="ChannelOutput"/> go through an
/// <see cref="ISpeechChunker"/>, an <see cref="ISpeechSynthesizer"/> and an <see cref="ISpeechPlayer"/>, one playback at
/// a time, publishing the <c>SpeechOutput*</c> events. Other output cases are ignored. Announcements
/// (<see cref="ICallAnnouncer"/>) queue with the messages.
/// </summary>
internal interface IOutboundSpeech : ICallAnnouncer, IAsyncDisposable
{
    /// <summary>What the caller heard; the session adds it to the channel as a capability.</summary>
    IPlaybackTracker Tracker { get; }

    /// <summary>True while a message is being played (paused or not) or waits to be.</summary>
    bool IsSpeaking { get; }

    /// <summary>True while the speech is paused by <see cref="PauseAsync"/>.</summary>
    bool IsPaused { get; }

    /// <summary>
    /// The caller started speaking: a reply may follow, so the text-to-speech connection is opened again if it has been
    /// idle long enough for its pool to have closed it (decision D20 (c)). Returns at once.
    /// </summary>
    void KeepWarm() { }

    /// <summary>
    /// Called, on the speech's own tasks, when a message's first piece goes to synthesis and when its first audio plays:
    /// the turn latency report (decision D20 (f)) reads them. Set once, before output arrives.
    /// </summary>
    Action<SpeechMilestone>? Milestones { get => null; set { } }

    /// <summary>
    /// Takes the channel's next output, in order. Returns once the output is queued: speech of a message runs on its own,
    /// after the message before it.
    /// </summary>
    ValueTask OnOutputAsync(ChannelOutput output, CancellationToken cancellationToken);

    /// <summary>
    /// Stops the message playing now, clears the call's queued audio and drops queued messages: barge-in or hang-up.
    /// Returns what was cut, or null when nothing played. Ends a pause: what was heard is what played up to the pause point.
    /// </summary>
    /// <remarks>
    /// A message whose playback ended short with nobody cutting it (the call ended under it) is cut too: the next
    /// interrupt with nothing playing returns it, once, so hang-up still learns what the caller heard.
    /// </remarks>
    ValueTask<SpeechCut?> InterruptAsync(CancellationToken cancellationToken);

    /// <summary>
    /// The conversation turn <paramref name="threadExecutionId"/> was cancelled, such as by a newer caller turn that
    /// superseded it: its messages are not spoken any further. Queued ones are dropped, the one playing is cut (the call's
    /// queued audio cleared), and other turns' speech goes on. Returns the cut of the message that was playing, with what
    /// the caller heard of it, or null when none of the turn's speech had started.
    /// </summary>
    ValueTask<SpeechCut?> CutTurnAsync(string threadExecutionId, CancellationToken cancellationToken) =>
        ValueTask.FromResult<SpeechCut?>(null);

    /// <summary>
    /// Pauses the speech at the point the caller has heard (barge-in that may be a false interruption). Synthesis goes on
    /// and its audio is kept; a message that starts while paused waits. Publishes <see cref="SpeechOutputPausedEvent"/>
    /// when a message was playing.
    /// </summary>
    /// <returns>False when nothing was speaking, so nothing was paused.</returns>
    ValueTask<bool> PauseAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Resumes paused speech from the pause point. Publishes <see cref="SpeechOutputResumedEvent"/> when a message was
    /// paused.
    /// </summary>
    /// <returns>False when the speech was not paused.</returns>
    ValueTask<bool> ResumeAsync(CancellationToken cancellationToken);
}

/// <summary>A point in the speech of one message, for the turn latency report.</summary>
/// <param name="MessageId">The assistant message.</param>
/// <param name="ExecutionId">The conversation turn that wrote it.</param>
/// <param name="Kind">What happened.</param>
/// <param name="Timestamp">When, on the speech's time provider (<see cref="TimeProvider.GetTimestamp"/>).</param>
internal sealed record SpeechMilestone(string MessageId, string? ExecutionId, SpeechMilestoneKind Kind, long Timestamp);

/// <summary>What a <see cref="SpeechMilestone"/> marks.</summary>
internal enum SpeechMilestoneKind
{
    /// <summary>The message's first piece of text went to synthesis.</summary>
    FirstPiece,

    /// <summary>The message's first audio started playing.</summary>
    FirstAudio
}

/// <summary>The message speech was cut short in, and what of it the caller heard.</summary>
/// <param name="MessageId">The assistant message.</param>
/// <param name="Heard">The text heard, from the start of the message.</param>
/// <param name="Played">How long it played.</param>
internal sealed record SpeechCut(string MessageId, string Heard, TimeSpan Played);
