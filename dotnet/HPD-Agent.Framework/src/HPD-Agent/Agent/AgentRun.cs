using System.Runtime.CompilerServices;

namespace HPD.Agent;

/// <summary>What a run does when its thread already has an active execution.</summary>
public enum AgentBusyBehavior
{
    /// <summary>Wait for the thread, then run.</summary>
    Wait,

    /// <summary>Do not run. <see cref="AgentRun.Started"/> reports <see cref="AgentRunStart.Busy"/>.</summary>
    Reject
}

/// <summary>Options for one <see cref="Agent.RunAsync(AgentInputEvent, AgentRunOptions?, CancellationToken)"/> call.</summary>
public sealed record AgentRunOptions
{
    /// <summary>What the run does when its thread is busy. Defaults to <see cref="AgentBusyBehavior.Wait"/>.</summary>
    public AgentBusyBehavior WhenBusy { get; init; } = AgentBusyBehavior.Wait;

    /// <summary>
    /// The thread controlling the run when the input targets a subagent's child thread, with
    /// <see cref="AgentInputEvent.AgentId"/> set to the subagent's agent id. The runtime admits the run
    /// only when the controller is the child's parent or holds a controller grant for it; otherwise the
    /// run fails with <c>subagent_unknown</c>, <c>subagent_route_mismatch</c>, or
    /// <c>subagent_controller_grant_required</c>. A queued continuation reports
    /// <see cref="AgentRunStart.Started"/> and completes with <see cref="AgentInputResult.Control"/>
    /// once admitted; the child runs in the background as an operation of the controller.
    /// Null runs the input directly.
    /// </summary>
    public ThreadKey? Controller { get; init; }
}

/// <summary>How a run started.</summary>
public abstract record AgentRunStart
{
    private AgentRunStart() { }

    /// <summary>The run owns its thread as this execution.</summary>
    public sealed record Started(string ThreadExecutionId, DateTimeOffset StartedAt) : AgentRunStart;

    /// <summary>The thread was busy and the run was rejected.</summary>
    public sealed record Busy(string? ActiveThreadExecutionId) : AgentRunStart;

    /// <summary>The input is a control, not work, so it starts no execution.</summary>
    public sealed record NoExecution : AgentRunStart;
}

/// <summary>
/// One run of an input. Await it for the result; <see cref="Started"/> completes as soon as the run
/// owns its thread, is rejected as busy, or turns out to start no execution.
/// </summary>
public sealed class AgentRun
{
    internal AgentRun(Task<AgentRunStart> started, Task<AgentInputResult> completion)
    {
        Started = started;
        Completion = completion;
    }

    /// <summary>Completes when the run starts. Faults or cancels when the run ends before starting.</summary>
    public Task<AgentRunStart> Started { get; }

    /// <summary>Completes with the run's result.</summary>
    public Task<AgentInputResult> Completion { get; }

    /// <summary>Awaits the run's result.</summary>
    public TaskAwaiter<AgentInputResult> GetAwaiter() => Completion.GetAwaiter();

    /// <summary>Configures how the result is awaited.</summary>
    public ConfiguredTaskAwaitable<AgentInputResult> ConfigureAwait(bool continueOnCapturedContext) =>
        Completion.ConfigureAwait(continueOnCapturedContext);
}

/// <summary>Reports a run's start once, from wherever in the pipeline the start is decided.</summary>
internal sealed class AgentRunStartSignal
{
    private readonly TaskCompletionSource<AgentRunStart> _start = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal Task<AgentRunStart> Task => _start.Task;

    internal void Started(string threadExecutionId, DateTimeOffset startedAt) =>
        _start.TrySetResult(new AgentRunStart.Started(threadExecutionId, startedAt));

    internal void Busy(string? activeThreadExecutionId) =>
        _start.TrySetResult(new AgentRunStart.Busy(activeThreadExecutionId));

    /// <summary>Settles a start the pipeline never reported, from the run's outcome.</summary>
    internal void Settle(Task<AgentInputResult> completion)
    {
        if (completion.IsCanceled)
            _start.TrySetCanceled();
        else if (completion.Exception is { } error)
            _start.TrySetException(error.InnerExceptions);
        else
            _start.TrySetResult(new AgentRunStart.NoExecution());
    }
}
