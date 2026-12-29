using System.Threading.Channels;
using Microsoft.Extensions.AI;

namespace HPD.Agent;

internal enum ActiveRuntimeInputState
{
    Accepting,
    Finishing,
    Finished
}

/// <summary>Input a running turn accepted, with the run scope it was sent with.</summary>
internal sealed record AcceptedTurnContinuation(
    IReadOnlyList<ChatMessage> Messages,
    string? ClientInputId,
    AgentRunScope? Scope,
    AgentNotificationInputEvent? Notification = null);

internal sealed class ActiveRuntimeInput
{
    private readonly Channel<AcceptedTurnContinuation> _continuations;
    private int _userInputs;
    private AgentInputCancellation? _cancellationInfo;
    internal AgentInputCancellation? CancellationInfo => Volatile.Read(ref _cancellationInfo);
    internal void RecordCancellation(AgentInputCancellation info)
        => Interlocked.CompareExchange(ref _cancellationInfo, info, null);

    internal ActiveRuntimeInput(AgentInputEvent input, CancellationTokenSource cancellation)
    {
        Input = input;
        Cancellation = cancellation;
        _continuations = Channel.CreateUnbounded<AcceptedTurnContinuation>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false
        });
    }

    internal AgentInputEvent Input { get; }
    internal CancellationTokenSource Cancellation { get; }

    // How long a superseded input may take to write the user's messages, its hooks included.
    private static readonly TimeSpan WritingWait = TimeSpan.FromSeconds(5);

    private readonly object _writingGate = new();
    private bool _written;

    /// <summary>Whether a newer input took this one's place.</summary>
    internal bool Superseded { get; private set; }

    /// <summary>Whether the user's messages are in the thread, or there are none.</summary>
    internal bool Written
    {
        get { lock (_writingGate) return _written; }
    }

    /// <summary>
    /// Cancels the input for a newer one. What the user said stays in the conversation: its hooks finish and its
    /// messages are written first, for at most <see cref="WritingWait"/>. An input that only writes ends by itself then.
    /// Any other cancellation is at once.
    /// </summary>
    internal void Supersede()
    {
        lock (_writingGate)
        {
            var waits = Superseded;
            Superseded = true;
            if (OnlyWrites || (!_written && Input.UserMessages.Count > 0))
            {
                // A still newer input does not start the wait again.
                if (waits)
                    return;
                CancelQuietly(static cancellation => cancellation.CancelAfter(WritingWait));
                return;
            }
        }
        CancelQuietly(static cancellation => cancellation.Cancel());
    }

    /// <summary>The user's messages are in the thread: a newer input that waits for that takes over now.</summary>
    internal void MarkWritten()
    {
        lock (_writingGate)
        {
            _written = true;
            if (!Superseded || OnlyWrites)
                return;
        }
        CancelQuietly(static cancellation => cancellation.Cancel());
    }

    private bool OnlyWrites => Input is AppendUserMessageInputEvent;

    private void CancelQuietly(Action<CancellationTokenSource> cancel)
    {
        try
        {
            cancel(Cancellation);
        }
        catch (ObjectDisposedException)
        {
            // The input ended.
        }
    }

    internal ActiveRuntimeInputState State { get; set; } = ActiveRuntimeInputState.Accepting;
    internal string? ThreadExecutionId => Input.ThreadExecutionId;

    /// <summary>Whether user messages (not notifications) joined the turn and wait for its next model call.</summary>
    internal bool UserInputWaiting => Volatile.Read(ref _userInputs) > 0;

    internal bool HasContinuations => _continuations.Reader.TryPeek(out _);

    internal bool TryAccept(AcceptedTurnContinuation continuation)
    {
        // Counted first, so the reader never takes one that is not counted yet.
        if (continuation.Notification is null) Interlocked.Increment(ref _userInputs);
        if (_continuations.Writer.TryWrite(continuation)) return true;
        if (continuation.Notification is null) Interlocked.Decrement(ref _userInputs);
        return false;
    }

    internal bool TryTake([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out AcceptedTurnContinuation? continuation)
    {
        if (!_continuations.Reader.TryRead(out continuation)) return false;
        if (continuation.Notification is null) Interlocked.Decrement(ref _userInputs);
        return true;
    }

    internal void Complete(Exception? error) => _continuations.Writer.TryComplete(error);
}

internal sealed class PreparedAgentWorkAdmission : IDisposable
{
    private readonly Action _commit;
    private readonly Action _abort;
    private int _state;

    internal PreparedAgentWorkAdmission(AgentInputEvent input, Action commit, Action abort)
    {
        Input = input ?? throw new ArgumentNullException(nameof(input));
        _commit = commit ?? throw new ArgumentNullException(nameof(commit));
        _abort = abort ?? throw new ArgumentNullException(nameof(abort));
    }

    internal AgentInputEvent Input { get; }

    internal void CommitVisible()
    {
        if (Interlocked.CompareExchange(ref _state, 1, 0) == 0)
            _commit();
    }

    public void Dispose()
    {
        if (Interlocked.CompareExchange(ref _state, 2, 0) == 0)
            _abort();
    }
}

internal sealed class AgentWorkScheduler
{
    private readonly object _gate;
    private readonly ChannelWriter<AgentInputEvent> _writer;
    private TaskCompletionSource _drained = CompletedDrain();
    private int _preparedCount;
    private bool _stopping;

    internal AgentWorkScheduler(object gate, ChannelWriter<AgentInputEvent> writer)
    {
        _gate = gate ?? throw new ArgumentNullException(nameof(gate));
        _writer = writer ?? throw new ArgumentNullException(nameof(writer));
    }

    internal PreparedAgentWorkAdmission Prepare(
        AgentInputEvent input,
        Action? reserveCompletion = null,
        Action? abortCompletion = null,
        Func<bool>? tryCommitToActiveTurn = null)
    {
        lock (_gate)
        {
            if (_stopping)
                throw new InvalidOperationException("Agent runtime is stopping and cannot prepare queued work.");
            reserveCompletion?.Invoke();
            if (_preparedCount++ == 0)
                _drained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        return new PreparedAgentWorkAdmission(
            input,
            commit: () =>
            {
                lock (_gate)
                {
                    var admitted = tryCommitToActiveTurn?.Invoke() == true || _writer.TryWrite(input);
                    if (!admitted)
                    {
                        System.Environment.FailFast(
                            "Agent work scheduler invariant violated: a shutdown-pinned prepared admission was not writable.");
                    }
                    ReleasePreparation();
                }
            },
            abort: () =>
            {
                lock (_gate)
                {
                    abortCompletion?.Invoke();
                    ReleasePreparation();
                }
            });
    }

    internal Task StopPreparing()
    {
        lock (_gate)
        {
            _stopping = true;
            return _drained.Task;
        }
    }

    private void ReleasePreparation()
    {
        if (--_preparedCount == 0)
            _drained.TrySetResult();
    }

    private static TaskCompletionSource CompletedDrain()
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        completion.SetResult();
        return completion;
    }
}
