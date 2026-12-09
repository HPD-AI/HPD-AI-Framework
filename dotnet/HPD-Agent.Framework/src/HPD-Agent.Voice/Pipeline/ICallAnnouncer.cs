namespace HPD.Agent.Voice.Pipeline;

/// <summary>
/// Speaks text on the call that is not part of the conversation, such as an approval prompt: no message, no history, no
/// <c>SpeechOutput*</c> events. Announcements queue behind the speech before them, one playback at a time, and the
/// caller can talk over them as over any speech (barge-in stops them; nothing is stored).
/// </summary>
internal interface ICallAnnouncer
{
    /// <summary>
    /// Queues <paramref name="text"/> to be spoken. The task completes when it has played, was cut or stopped, or could
    /// not be spoken; it never faults.
    /// </summary>
    Task AnnounceAsync(string text, CancellationToken cancellationToken);

    /// <summary>Stops the announcements playing or queued; other speech goes on.</summary>
    ValueTask StopAnnouncementsAsync(CancellationToken cancellationToken);
}
