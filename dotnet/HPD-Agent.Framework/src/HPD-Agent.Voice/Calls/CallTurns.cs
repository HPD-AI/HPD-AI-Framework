using System.Collections.Concurrent;
using HPD.Agent.Channels;
using HPD.Agent.Middleware;

namespace HPD.Agent.Voice;

/// <summary>
/// The turns a chat call sent whose message may not be saved yet, in order, and whether its caller has gone. With
/// <see cref="VoiceOptions.WhenBusy"/> other than interrupt several can wait at once. Thread-safe: the turn loop, the output
/// reader and the runs' hooks report to it.
/// </summary>
internal sealed class CallTurns(CallTurnGate gate, TimeProvider time)
{
    private readonly object _gate = new();
    private readonly List<SentTurn> _turns = [];
    private bool _over;

    /// <summary>When the caller hung up.</summary>
    public long? OverSince { get; private set; }

    /// <summary>The thread of a call whose caller hung up.</summary>
    public ThreadKey? OverOn { get; private set; }

    /// <summary>The turn is about to be sent.</summary>
    public SentTurn Sending(ChannelInput input)
    {
        var turn = new SentTurn(this, input);
        SentTurn[] cancelled;
        lock (_gate)
        {
            // Cancelled because the caller went on talking: what that left unsaved stays so.
            cancelled = [.. _turns.Where(static earlier => earlier.Ended)];
            _turns.RemoveAll(static earlier => earlier.Ended);
            _turns.Add(turn);
        }
        Array.ForEach(cancelled, gate.Forget);
        gate.Watch(turn);
        return turn;
    }

    /// <summary>The turn was not taken: it runs nowhere.</summary>
    public void Withdrawn(SentTurn turn)
    {
        lock (_gate)
            _turns.Remove(turn);
        gate.Forget(turn);
    }

    /// <summary>The turn was sent, and <paramref name="admission"/> says what became of it.</summary>
    public void Admitted(SentTurn turn, AgentAdmission admission)
    {
        switch (admission)
        {
            case AgentAdmission.Started run:
                Runs(turn, run.ThreadExecutionId);
                break;
            case AgentAdmission.Interrupted run:
                Runs(turn, run.ThreadExecutionId);
                break;
            case AgentAdmission.Joined or AgentAdmission.Queued:
                // It runs as part of a turn, or later: its message tells which.
                break;
            default:
                Withdrawn(turn);
                break;
        }
    }

    /// <summary>
    /// An execution starts to answer the turn, with messages of someone else when <paramref name="shared"/>. False when the
    /// caller has gone and nobody is to answer.
    /// </summary>
    public bool TryRun(SentTurn turn, string? executionId, bool shared)
    {
        // In one step with HangUp: a turn either is seen running at the hang-up, or does not start.
        lock (_gate)
        {
            if (_over && !shared)
            {
                turn.HeldBack = true;
                return false;
            }
            turn.ExecutionId = executionId;
            turn.Shared = shared;
            return true;
        }
    }

    /// <summary>
    /// An execution ended. One that was not cancelled settled its turns: a message it did not save was refused by a hook,
    /// or has been removed since, and is not saved after it either.
    /// </summary>
    public void Finished(string? executionId, bool cancelled)
    {
        if (executionId is null)
            return;
        SentTurn[] done;
        lock (_gate)
        {
            done = [.. _turns.Where(turn => turn.ExecutionId == executionId && !turn.HeldBack)];
            foreach (var turn in done)
                turn.Ended = true;
            if (!cancelled)
                _turns.RemoveAll(done.Contains);
        }
        if (!cancelled)
            Array.ForEach(done, gate.Forget);
    }

    /// <summary>The caller hung up: from now on no turn of the call starts.</summary>
    public void HangUp(ThreadKey? thread)
    {
        lock (_gate)
        {
            _over = true;
            OverOn = thread;
            OverSince = time.GetTimestamp();
        }
    }

    /// <summary>The turns whose message may not be saved, oldest first.</summary>
    public IReadOnlyList<SentTurn> Unsettled()
    {
        lock (_gate)
            return [.. _turns];
    }

    /// <summary>The call is done with what it sent.</summary>
    public void Close() => gate.Sweep();

    private void Runs(SentTurn turn, string executionId)
    {
        lock (_gate)
            turn.ExecutionId = executionId;
    }
}

/// <summary>A turn a call sent.</summary>
internal sealed class SentTurn(CallTurns call, ChannelInput input)
{
    public CallTurns Call => call;

    public ChannelInput Input => input;

    /// <summary>The input as it is sent. Its client input ID is the message's: hooks that write the message anew keep it, and
    /// the thread's events name it, so the turn's execution is known whatever they do.</summary>
    public ChannelInput ToSend => input.ClientInputId is null ? input with { ClientInputId = input.MessageId } : input;

    /// <summary>The execution that runs it as a turn of its own; null while it waits, or joined a running turn.</summary>
    public volatile string? ExecutionId;

    /// <summary>Whether <see cref="ExecutionId"/> also answers someone else, so a hang-up does not cancel it.</summary>
    public volatile bool Shared;

    /// <summary>Whether the call kept it from starting, since its caller had gone: its execution ended without an answer.</summary>
    public volatile bool HeldBack;

    /// <summary>Whether the output said that <see cref="ExecutionId"/> has ended.</summary>
    public volatile bool Ended;
}

/// <summary>
/// Keeps a call's turns from starting once the caller has gone: a turn that waited for the thread, or words that joined a
/// turn which ended without reading them. The call saves those words itself, without an answer.
/// </summary>
internal sealed class CallTurnGate(TimeProvider time) : IAgentMiddleware
{
    // How long the turns of an ended call are still held back. Another client's turn they joined can run on after it.
    private static readonly TimeSpan Kept = TimeSpan.FromHours(1);

    private readonly ConcurrentDictionary<string, SentTurn> _turns = new(StringComparer.Ordinal);

    public void Watch(SentTurn turn)
    {
        if (turn.Input.MessageId is { } messageId)
            _turns[messageId] = turn;
    }

    public void Forget(SentTurn turn)
    {
        if (turn.Input.MessageId is { } messageId)
            _turns.TryRemove(messageId, out _);
    }

    /// <summary>A call ended: forgets the turns that can no longer start.</summary>
    public void Sweep()
    {
        foreach (var turn in _turns.Values)
        {
            if (turn.Call.OverSince is { } since &&
                (turn is { ExecutionId: not null, Shared: false } || time.GetElapsedTime(since) > Kept))
                Forget(turn);
        }
    }

    public async Task BeforeInputAsync(BeforeInputContext context, CancellationToken cancellationToken)
    {
        if (_turns.IsEmpty || context.Input is not UserMessagesInputEvent { Messages: { Count: > 0 } messages } input)
            return;
        var answered = messages.Count;
        var turns = new List<SentTurn>(messages.Count);
        if (input.ClientInputId is { } sentAs && _turns.TryGetValue(sentAs, out var one))
        {
            // The input is the turn, even when a hook before this one wrote its messages anew.
            turns.AddRange(Enumerable.Repeat(one, messages.Count));
        }
        else
        {
            foreach (var message in messages)
            {
                if (message.MessageId is { } messageId && _turns.TryGetValue(messageId, out var turn))
                    turns.Add(turn);
            }
            // A hook before this one may have written messages anew without their ID. The thread's events name what the
            // execution answers as it was sent. They are read only for a call that is over, on its own thread.
            if (turns.Count < messages.Count &&
                input is { SessionId: { } sessionId, ThreadId: { } threadId, ThreadExecutionId: { } executionId } &&
                context.SessionStore is { } store &&
                _turns.Values.Any(turn => turn.Call.OverOn == new ThreadKey(sessionId, threadId)))
            {
                var events = await store.CollectThreadEventsAsync(new ThreadKey(sessionId, threadId), cancellationToken).ConfigureAwait(false) ?? [];
                if (events.OfType<ThreadExecutionStartedEvent>().LastOrDefault(started => started.ThreadExecutionId == executionId) is { } start)
                {
                    answered = start.Inputs.Count;
                    turns.Clear();
                    foreach (var sent in start.Inputs)
                    {
                        if (sent.ClientInputId is { } sentId && _turns.TryGetValue(sentId, out var turn))
                            turns.Add(turn);
                    }
                }
            }
        }
        if (turns.Count == 0)
            return;
        // Someone else's message is answered, whoever else has gone.
        var shared = turns.Count < answered;
        var wanted = false;
        foreach (var turn in turns)
            wanted |= turn.Call.TryRun(turn, input.ThreadExecutionId, shared);
        if (!wanted)
        {
            context.CancelInput("the call ended");
            turns.ForEach(Forget);
        }
    }
}
