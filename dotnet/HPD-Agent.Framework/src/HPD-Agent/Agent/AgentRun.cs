using System.Runtime.CompilerServices;

namespace HPD.Agent;

/// <summary>What a run does when its thread already has an active execution.</summary>
public enum AgentBusyBehavior
{
    /// <summary>
    /// A user message joins the running turn when that turn is the same agent's and still accepts input; messages the
    /// turn never reads run as one follow-up turn. Otherwise the run behaves as <see cref="Queue"/>. The default.
    /// </summary>
    Join,

    /// <summary>
    /// Wait for the thread, behind any execution of any agent, then run as a turn of its own.
    /// <see cref="AgentRun.Started"/> reports <see cref="AgentRunStart.Queued"/> while it waits.
    /// </summary>
    Queue,

    /// <summary>
    /// Cancel the running execution, whichever agent runs it, then run once the thread is free. The host or channel
    /// chooses this, never a remote client: it ends another caller's turn.
    /// </summary>
    Interrupt,

    /// <summary>Do not run. <see cref="AgentRun.Started"/> reports <see cref="AgentRunStart.Busy"/>.</summary>
    Reject
}

/// <summary>Options for one <see cref="Agent.RunAsync(AgentInputEvent, AgentRunOptions?, CancellationToken)"/> call.</summary>
public sealed record AgentRunOptions
{
    /// <summary>What the run does when its thread is busy. Defaults to <see cref="AgentBusyBehavior.Join"/>.</summary>
    public AgentBusyBehavior WhenBusy { get; init; } = AgentBusyBehavior.Join;

    /// <summary>
    /// A thread this run's events are also routed beneath, so observing it and its descendants sees them. Pending
    /// request lookups follow the same route. Child agents inherit it. It applies to this run only.
    /// </summary>
    public ThreadKey? EventRoot { get; init; }

    /// <summary>Labels stamped on this run's events as <see cref="AgentEvent.Labels"/>. Child agents inherit them.</summary>
    public IReadOnlyDictionary<string, string>? Labels { get; init; }

    /// <summary>
    /// The form the model's answers must take, such as <c>ChatResponseFormat.ForJsonSchema(schema)</c>. It applies to
    /// this run only; child agents do not inherit it. The turn's text is then in that form.
    /// </summary>
    public Microsoft.Extensions.AI.ChatResponseFormat? ResponseFormat { get; init; }
}

/// <summary>How a run started.</summary>
public abstract record AgentRunStart
{
    private AgentRunStart() { }

    /// <summary>The run owns its thread as this execution.</summary>
    public sealed record Started(string ThreadExecutionId, DateTimeOffset StartedAt) : AgentRunStart;

    /// <summary>The thread was busy and the run was rejected.</summary>
    public sealed record Busy(string? ActiveThreadExecutionId) : AgentRunStart;

    /// <summary>
    /// The thread is busy with an execution the run cannot join, so the run waits for it and then starts.
    /// Its own execution appears on the thread's event stream when it does.
    /// </summary>
    public sealed record Queued(string ActiveThreadExecutionId) : AgentRunStart;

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

    internal void Queued(string activeThreadExecutionId) =>
        _start.TrySetResult(new AgentRunStart.Queued(activeThreadExecutionId));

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
