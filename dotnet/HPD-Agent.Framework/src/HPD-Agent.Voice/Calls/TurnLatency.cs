using HPD.Agent.Channels;
using HPD.Agent.Voice.Pipeline;

namespace HPD.Agent.Voice;

/// <summary>
/// Measures each caller turn of a call (decision D20 (f)) and publishes one <see cref="CallTurnLatencyEvent"/> for it.
/// The turn loop reports the caller's side (end of speech, commits, the send and its preemptive reply); the channel's
/// output and the outbound speech report the reply's side. The reply is the next turn started by the caller after the
/// send. Thread-safe: its reports come from the turn loop, the output reader and the speech's tasks.
/// </summary>
internal sealed class TurnLatency(string callId, string callerId, IVoiceEventSink events, TimeProvider time)
{
    private readonly object _gate = new();
    private readonly List<long> _commits = [];
    private long? _speechEnded;
    private Pending? _pending;

    /// <summary>The caller stopped speaking.</summary>
    public void SpeechEnded()
    {
        lock (_gate)
            _speechEnded = time.GetTimestamp();
    }

    /// <summary>A final transcript of the pending turn's speech arrived.</summary>
    public void Committed()
    {
        lock (_gate)
            _commits.Add(time.GetTimestamp());
    }

    /// <summary>The pending turn was let go without being sent.</summary>
    public void Dropped()
    {
        lock (_gate)
            _commits.Clear();
    }

    /// <summary>The caller's turn <paramref name="messageId"/> was sent, with or without a preemptive reply.</summary>
    public void Sent(string messageId, PreparedReply? prepared, int attempts)
    {
        Pending? previous;
        lock (_gate)
        {
            var now = time.GetTimestamp();
            var end = _speechEnded ?? now;
            previous = _pending;
            _pending = new Pending(messageId, end, [.. _commits.Select(at => Between(end, at))], Between(end, now), prepared, attempts);
            _commits.Clear();
        }
        if (previous is not null)
            _ = PublishAsync(previous);
    }

    /// <summary>The turn last <see cref="Sent"/> did not reach the agent: nothing will answer it, so nothing is measured.</summary>
    public void Withdrawn()
    {
        lock (_gate)
            _pending = null;
    }

    /// <summary>An output of the channel: the reply turn's start and its first text.</summary>
    public void OnOutput(ChannelOutput output)
    {
        lock (_gate)
        {
            if (_pending is not { } pending)
                return;
            switch (output)
            {
                case ChannelOutput.TurnStarted started when pending.ExecutionId is null &&
                                                           started.Inputs.Any(input => input.AuthorId == callerId):
                    pending.ExecutionId = ExecutionOf(output);
                    pending.TurnStarted = Since(pending.SpeechEnded);
                    break;
                case ChannelOutput.TextDelta or ChannelOutput.TextCompleted when pending.FirstText is null &&
                                                                               pending.ExecutionId is { } execution &&
                                                                               ExecutionOf(output) == execution:
                    pending.FirstText = Since(pending.SpeechEnded);
                    break;
                case ChannelOutput.TurnFinished or ChannelOutput.TurnFailed when pending.ExecutionId is { } finished &&
                                                                                ExecutionOf(output) == finished:
                    _pending = null;
                    _ = PublishAsync(pending);
                    break;
            }
        }
    }

    /// <summary>A point in the speech of a message: the reply's first piece and first audio.</summary>
    public void OnSpeech(SpeechMilestone milestone)
    {
        Pending? done = null;
        lock (_gate)
        {
            if (_pending is not { ExecutionId: { } execution } pending || milestone.ExecutionId != execution)
                return;
            var at = Between(pending.SpeechEnded, milestone.Timestamp);
            if (milestone.Kind == SpeechMilestoneKind.FirstPiece)
                pending.FirstPiece ??= at;
            else
            {
                pending.FirstAudio ??= at;
                done = pending;
                _pending = null;
            }
        }
        if (done is not null)
            _ = PublishAsync(done);
    }

    /// <summary>The call ended: a turn still measured is published as it is.</summary>
    public Task FlushAsync()
    {
        Pending? pending;
        lock (_gate)
        {
            pending = _pending;
            _pending = null;
        }
        return pending is null ? Task.CompletedTask : PublishAsync(pending);
    }

    private async Task PublishAsync(Pending pending)
    {
        var preparation = pending.Prepared?.Preparation;
        var outcome = preparation is null
            ? (pending.Attempts > 0 ? "withdrawn" : "none")
            : preparation.Outcome.IsCompleted
                ? preparation.Outcome.Result.ToString().ToLowerInvariant()
                : "withdrawn";
        var replyStarted = outcome == "adopted"
            ? Between(pending.SpeechEnded, pending.Prepared!.StartedAt)
            : pending.TurnStarted;
        try
        {
            await events.PublishAsync(
                new CallTurnLatencyEvent(
                    callId, pending.MessageId, pending.Commits, pending.EndOfTurn, outcome, pending.Attempts, replyStarted,
                    pending.FirstText, pending.FirstPiece, pending.FirstAudio),
                CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
            // A trace: a failure to publish it changes nothing.
        }
    }

    private TimeSpan Since(long from) => time.GetElapsedTime(from);

    private TimeSpan Between(long from, long to) =>
        to >= from ? time.GetElapsedTime(from, to) : -time.GetElapsedTime(to, from);

    private static string? ExecutionOf(ChannelOutput output) =>
        output.Source.Event.ThreadExecutionId ?? output.Source.Route.ThreadExecutionId;

    private sealed class Pending(
        string messageId,
        long speechEnded,
        IReadOnlyList<TimeSpan> commits,
        TimeSpan endOfTurn,
        PreparedReply? prepared,
        int attempts)
    {
        public string MessageId { get; } = messageId;
        public long SpeechEnded { get; } = speechEnded;
        public IReadOnlyList<TimeSpan> Commits { get; } = commits;
        public TimeSpan EndOfTurn { get; } = endOfTurn;
        public PreparedReply? Prepared { get; } = prepared;
        public int Attempts { get; } = attempts;
        public string? ExecutionId { get; set; }
        public TimeSpan? TurnStarted { get; set; }
        public TimeSpan? FirstText { get; set; }
        public TimeSpan? FirstPiece { get; set; }
        public TimeSpan? FirstAudio { get; set; }
    }
}
