using HPD.Agent.Hosting.Data;

namespace HPD.Agent.TUI.Threads;

/// <summary>How an event reached a <see cref="ThreadProjection"/>.</summary>
public enum ThreadEventPhase
{
    /// <summary>It happened while the thread was observed.</summary>
    Live,

    /// <summary>It was read from the thread's history before live events, or again after a reconnect.</summary>
    Replay,

    /// <summary>It came from a <see cref="ThreadSnapshot"/> passed to <see cref="ThreadProjection.Rehydrate"/>.</summary>
    Rehydrate
}

/// <summary>Where an event applied to a <see cref="ThreadProjection"/> came from.</summary>
public sealed record ThreadEventContext
{
    /// <summary>An event that happened while observed, on the projection's own thread.</summary>
    public static ThreadEventContext Live { get; } = new();

    /// <summary>How the event arrived. Defaults to <see cref="ThreadEventPhase.Live"/>.</summary>
    public ThreadEventPhase Phase { get; init; } = ThreadEventPhase.Live;

    /// <summary>The thread that raised the event; null for the projection's own thread, or when not known.</summary>
    public ThreadKey? Thread { get; init; }

    /// <summary>0 for the projection's own thread, plus one for each subagent level beneath it.</summary>
    public int Depth { get; init; }

    /// <summary>The observation's position after the event, when it came from an observation.</summary>
    public ThreadSetCursor? Cursor { get; init; }
}

/// <summary>
/// Keeps application state from a thread's events, beside what a <see cref="ThreadProjection"/> keeps: a reducer run
/// for every event, during replay and rehydration as for live events. Add it with
/// <see cref="ThreadProjectionOptions.Extensions"/> and read its state with
/// <see cref="ThreadProjection.GetExtensionState{TState}(ThreadEventExtension{TState})"/>.
/// </summary>
/// <remarks>Extension state should be immutable: <see cref="ThreadProjection.Reset"/> sets it back to the initial state.</remarks>
public abstract class ThreadEventExtension
{
    private protected ThreadEventExtension(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        Key = key;
    }

    /// <summary>The key the state is kept under; unique in a projection.</summary>
    public string Key { get; }

    /// <summary>The type of the state.</summary>
    public abstract Type StateType { get; }

    internal abstract object? Initial { get; }

    internal abstract bool MatchesEvent(AgentEvent @event);

    internal abstract object? ReduceState(object? state, AgentEvent @event, ThreadEventContext context);

    /// <summary>Creates an extension from delegates.</summary>
    /// <param name="key">The key the state is kept under.</param>
    /// <param name="initialState">The state before any event.</param>
    /// <param name="reduce">Returns the state after an event; return the state passed in when nothing changed.</param>
    /// <param name="matches">Which events reach <paramref name="reduce"/>; null for every event.</param>
    public static ThreadEventExtension<TState> Create<TState>(
        string key,
        TState initialState,
        Func<TState, AgentEvent, ThreadEventContext, TState> reduce,
        Func<AgentEvent, bool>? matches = null)
    {
        ArgumentNullException.ThrowIfNull(reduce);
        return new DelegateExtension<TState>(key, initialState, reduce, matches);
    }

    private sealed class DelegateExtension<TState>(
        string key,
        TState initialState,
        Func<TState, AgentEvent, ThreadEventContext, TState> reduce,
        Func<AgentEvent, bool>? matches) : ThreadEventExtension<TState>(key, initialState)
    {
        public override bool Matches(AgentEvent @event) => matches?.Invoke(@event) ?? true;

        public override TState Reduce(TState state, AgentEvent @event, ThreadEventContext context)
            => reduce(state, @event, context);
    }
}

/// <summary>A <see cref="ThreadEventExtension"/> keeping state of type <typeparamref name="TState"/>.</summary>
/// <typeparam name="TState">The state; immutable.</typeparam>
public abstract class ThreadEventExtension<TState> : ThreadEventExtension
{
    /// <summary>Creates an extension.</summary>
    /// <param name="key">The key the state is kept under.</param>
    /// <param name="initialState">The state before any event.</param>
    protected ThreadEventExtension(string key, TState initialState) : base(key) => InitialState = initialState;

    /// <summary>The state before any event.</summary>
    public TState InitialState { get; }

    /// <inheritdoc />
    public override Type StateType => typeof(TState);

    internal override object? Initial => InitialState;

    /// <summary>Which events reach <see cref="Reduce"/>. Defaults to every event.</summary>
    /// <param name="event">The event.</param>
    public virtual bool Matches(AgentEvent @event) => true;

    /// <summary>Returns the state after <paramref name="event"/>; return <paramref name="state"/> when nothing changed.</summary>
    /// <param name="state">The state before the event.</param>
    /// <param name="event">The event.</param>
    /// <param name="context">Where the event came from.</param>
    public abstract TState Reduce(TState state, AgentEvent @event, ThreadEventContext context);

    internal override bool MatchesEvent(AgentEvent @event) => Matches(@event);

    internal override object? ReduceState(object? state, AgentEvent @event, ThreadEventContext context)
        => Reduce((TState)state!, @event, context);
}

/// <summary>Settings for a <see cref="ThreadProjection"/>.</summary>
public sealed record ThreadProjectionOptions
{
    /// <summary>The extensions that keep application state from the thread's events.</summary>
    public IReadOnlyList<ThreadEventExtension> Extensions { get; init; } = [];
}

/// <summary>A thread's history and state, read at one point, for <see cref="ThreadProjection.Rehydrate"/>.</summary>
public sealed record ThreadSnapshot
{
    /// <summary>The thread, when read.</summary>
    public ThreadDto? Thread { get; init; }

    /// <summary>The thread's events up to <see cref="ObservedCursor"/>, oldest first.</summary>
    public IReadOnlyList<ThreadSnapshotEvent> Events { get; init; } = [];

    /// <summary>The thread's journal head when its state was read.</summary>
    public ThreadJournalCursor? ObservedCursor { get; init; }

    /// <summary>The running execution, if any.</summary>
    public ThreadExecutionDto? ActiveExecution { get; init; }

    /// <summary>The thread's executions, oldest first, when read.</summary>
    public IReadOnlyList<ThreadExecutionDto> Executions { get; init; } = [];

    /// <summary>
    /// The requests waiting for an answer, when the thread's state was read. A request in <see cref="Events"/> that is
    /// not among them is no longer pending. Null when not known: requests in the events then stay pending until their
    /// answer or end is seen.
    /// </summary>
    public IReadOnlyList<PendingAgentRequestDto>? PendingRequests { get; init; }
}

/// <summary>One event of a <see cref="ThreadSnapshot"/>, with the thread that raised it.</summary>
/// <param name="Event">The event.</param>
/// <param name="Thread">The thread that raised it; null for the snapshot's own thread.</param>
/// <param name="Depth">0 for the snapshot's own thread, plus one for each subagent level beneath it.</param>
public sealed record ThreadSnapshotEvent(AgentEvent Event, ThreadKey? Thread = null, int Depth = 0)
{
    /// <summary>An event of the snapshot's own thread.</summary>
    /// <param name="event">The event.</param>
    public static implicit operator ThreadSnapshotEvent(AgentEvent @event) => new(@event);
}
