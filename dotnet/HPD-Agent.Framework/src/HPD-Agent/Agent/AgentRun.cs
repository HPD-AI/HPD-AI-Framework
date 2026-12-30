using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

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
    /// <see cref="AgentRun.Started"/> reports <see cref="AgentAdmission.Queued"/> while it waits.
    /// </summary>
    Queue,

    /// <summary>
    /// Cancel the running execution, whichever agent runs it, then run once the thread is free. The host or channel
    /// chooses this, never a remote client: it ends another caller's turn. <see cref="AgentRun.Started"/> reports
    /// <see cref="AgentAdmission.Interrupted"/> when it cancelled one. A user message the cancelled execution has not
    /// written yet is kept: its hooks finish and it is written first, for at most 5 seconds each. Of several inputs that
    /// interrupt one another in quick succession, only the last is answered.
    /// </summary>
    Interrupt,

    /// <summary>Do not run. <see cref="AgentRun.Started"/> reports <see cref="AgentAdmission.Rejected"/>.</summary>
    Reject
}

/// <summary>Options for one <see cref="Agent.RunAsync(AgentInputEvent, AgentRunOptions?, CancellationToken)"/> call.</summary>
public sealed record AgentRunOptions
{
    /// <summary>
    /// What the run does when its thread is busy. Null uses the agent's <see cref="AgentConfig.WhenBusy"/>, which
    /// defaults to <see cref="AgentBusyBehavior.Join"/>.
    /// </summary>
    public AgentBusyBehavior? WhenBusy { get; init; }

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

    /// <summary>
    /// The channel the run answers, and who sent its input. Only <see cref="Channels.AgentChannel"/> sets it, so a
    /// client cannot claim a channel. Child agents inherit it.
    /// </summary>
    internal Channels.AgentRunChannel? Channel { get; init; }
}

/// <summary>How the runtime admitted a run's input.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(Started), "started")]
[JsonDerivedType(typeof(Joined), "joined")]
[JsonDerivedType(typeof(Queued), "queued")]
[JsonDerivedType(typeof(Interrupted), "interrupted")]
[JsonDerivedType(typeof(Rejected), "rejected")]
[JsonDerivedType(typeof(Duplicate), "duplicate")]
[JsonDerivedType(typeof(NoExecution), "noExecution")]
public abstract record AgentAdmission
{
    private AgentAdmission() { }

    /// <summary>The run owns its thread as this execution.</summary>
    public sealed record Started(string ThreadExecutionId, DateTimeOffset StartedAt) : AgentAdmission;

    /// <summary>The message joined the running turn of this execution; the run starts no turn of its own.</summary>
    public sealed record Joined(string ThreadExecutionId) : AgentAdmission;

    /// <summary>
    /// The thread is busy with an execution the run cannot join, so the run waits for it and then starts.
    /// Its own execution appears on the thread's event stream when it does.
    /// </summary>
    public sealed record Queued(string ActiveThreadExecutionId) : AgentAdmission;

    /// <summary>The run cancelled the execution that held the thread and now owns it as this execution.</summary>
    public sealed record Interrupted(
        string CancelledThreadExecutionId,
        string ThreadExecutionId,
        DateTimeOffset StartedAt) : AgentAdmission;

    /// <summary>The thread was busy and the run asked not to wait, so it did not run.</summary>
    public sealed record Rejected(string? ActiveThreadExecutionId) : AgentAdmission;

    /// <summary>
    /// The session already received an input with this <c>ClientInputId</c> inside its retention window, such as a
    /// retried webhook, so the run did nothing.
    /// </summary>
    public sealed record Duplicate(string ClientInputId) : AgentAdmission;

    /// <summary>The input is a control, not work, so it starts no execution.</summary>
    public sealed record NoExecution : AgentAdmission;
}

/// <summary>
/// One run of an input. Await it for the result; <see cref="Started"/> completes with the run's admission as soon
/// as it is decided: the run owns its thread, joined the running turn, waits for the thread, was rejected, or
/// starts no execution.
/// </summary>
public sealed class AgentRun
{
    internal AgentRun(Task<AgentAdmission> started, Task<AgentInputResult> completion)
    {
        Started = started;
        Completion = completion;
    }

    /// <summary>Completes with the run's admission. Faults or cancels when the run ends before it is admitted.</summary>
    public Task<AgentAdmission> Started { get; }

    /// <summary>Completes with the run's result.</summary>
    public Task<AgentInputResult> Completion { get; }

    /// <summary>Awaits the run's result.</summary>
    public TaskAwaiter<AgentInputResult> GetAwaiter() => Completion.GetAwaiter();

    /// <summary>Configures how the result is awaited.</summary>
    public ConfiguredTaskAwaitable<AgentInputResult> ConfigureAwait(bool continueOnCapturedContext) =>
        Completion.ConfigureAwait(continueOnCapturedContext);
}

/// <summary>Reports a run's admission once, from wherever in the pipeline it is decided.</summary>
internal sealed class AgentRunAdmissionSignal
{
    private readonly TaskCompletionSource<AgentAdmission> _admission = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private string? _cancelledThreadExecutionId;

    internal Task<AgentAdmission> Task => _admission.Task;

    /// <summary>Records the execution this run cancelled, so its start reports <see cref="AgentAdmission.Interrupted"/>.</summary>
    internal void Interrupting(string cancelledThreadExecutionId) =>
        _cancelledThreadExecutionId = cancelledThreadExecutionId;

    internal void Started(string threadExecutionId, DateTimeOffset startedAt) =>
        _admission.TrySetResult(_cancelledThreadExecutionId is { } cancelled
            ? new AgentAdmission.Interrupted(cancelled, threadExecutionId, startedAt)
            : new AgentAdmission.Started(threadExecutionId, startedAt));

    /// <summary>Reports a wait for the thread. An interrupting run waits only for the turn it cancelled to stop,
    /// so it reports <see cref="AgentAdmission.Interrupted"/> when it starts instead.</summary>
    internal void Queued(string activeThreadExecutionId)
    {
        if (_cancelledThreadExecutionId is null)
            _admission.TrySetResult(new AgentAdmission.Queued(activeThreadExecutionId));
    }

    /// <summary>Reports an admission that ends the run without a turn of its own: joined, rejected or a duplicate.</summary>
    internal AgentInputResult.NotRun NotRun(AgentAdmission admission)
    {
        _admission.TrySetResult(admission);
        return new AgentInputResult.NotRun(admission);
    }

    /// <summary>Settles a start the pipeline never reported, from the run's outcome.</summary>
    internal void Settle(Task<AgentInputResult> completion)
    {
        if (completion.IsCanceled)
            _admission.TrySetCanceled();
        else if (completion.Exception is { } error)
            _admission.TrySetException(error.InnerExceptions);
        else
            _admission.TrySetResult(new AgentAdmission.NoExecution());
    }
}
