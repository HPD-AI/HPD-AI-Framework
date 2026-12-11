using System.Runtime.CompilerServices;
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

    /// <summary>
    /// The calling extension's rows: add, update or remove them by id while
    /// <see cref="ThreadEventExtension{TState}.Reduce"/> runs. Using it anywhere else throws.
    /// </summary>
    public ThreadExtensionItems Items => Writer ?? ThreadExtensionItems.Detached;

    internal ThreadExtensionItems? Writer { get; init; }

    /// <summary>
    /// Claims a tool call for the calling extension, which then shows it with its own rows instead: the call stays in
    /// the projection (<see cref="ToolCall.ClaimedBy"/> names the extension) but views leave it out, and
    /// <see cref="ThreadToolGroups"/> does not group it. A claim can come before the call starts; it applies when the
    /// call appears. The first extension to claim a call keeps it. Call it only while
    /// <see cref="ThreadEventExtension{TState}.Reduce"/> runs.
    /// </summary>
    /// <param name="callId">The tool call's id.</param>
    /// <exception cref="InvalidOperationException">Called outside a projection's reduce.</exception>
    public void Claim(string callId) => Items.Claim(callId);
}

/// <summary>
/// An extension's own rows in a <see cref="ThreadProjection"/>, written from
/// <see cref="ThreadEventExtension{TState}.Reduce"/> through <see cref="ThreadEventContext.Items"/>.
/// </summary>
/// <remarks>
/// A new row goes where its event arrives: into the running turn's work, as a <see cref="ThreadExtensionPart"/>, when a
/// turn runs on the event's thread, and otherwise onto the timeline, as a <see cref="ThreadExtensionItem"/>. Events of a
/// subagent's thread put rows in that thread's projection (<see cref="ThreadProjection.Children"/>). Ids are scoped by
/// extension, so writing an id again (an event read again after a reconnect, or on rehydration) updates the row in place.
/// Writes take effect when the reducer returns; a reducer that throws writes nothing.
/// </remarks>
public sealed class ThreadExtensionItems
{
    internal static readonly ThreadExtensionItems Detached = new();

    private readonly List<Write> _writes = [];
    private string? _key;

    internal ThreadExtensionItems()
    {
    }

    /// <summary>Adds the row <paramref name="id"/>, or replaces the payload of the row with that id, keeping its place.</summary>
    /// <param name="id">The row's id, unique for the extension.</param>
    /// <param name="payload">What the row shows; a view picks how to draw it by its type.</param>
    /// <exception cref="InvalidOperationException">Called outside a projection's reduce.</exception>
    public void Upsert(string id, object payload)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentNullException.ThrowIfNull(payload);
        _writes.Add(new Write(WriteKind.Upsert, ActiveKey(), id, payload));
    }

    /// <summary>Removes the row <paramref name="id"/>, if there is one.</summary>
    /// <param name="id">The row's id.</param>
    /// <exception cref="InvalidOperationException">Called outside a projection's reduce.</exception>
    public void Remove(string id)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        _writes.Add(new Write(WriteKind.Remove, ActiveKey(), id, null));
    }

    internal void Claim(string callId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(callId);
        _writes.Add(new Write(WriteKind.Claim, ActiveKey(), callId, null));
    }

    internal void Begin(string key)
    {
        _writes.Clear();
        _key = key;
    }

    internal Write[] End(bool keep)
    {
        _key = null;
        var writes = keep ? _writes.ToArray() : [];
        _writes.Clear();
        return writes;
    }

    private string ActiveKey()
        => _key ?? throw new InvalidOperationException(
            "Extension rows and claims can only be written while a projection runs the extension's Reduce.");

    internal enum WriteKind
    {
        Upsert,
        Remove,
        Claim
    }

    internal readonly record struct Write(WriteKind Kind, string Key, string Id, object? Payload);
}

/// <summary>
/// Keeps application state from a thread's events, beside what a <see cref="ThreadProjection"/> keeps: a reducer run
/// for every event, during replay and rehydration as for live events. Add it with
/// <see cref="ThreadProjectionOptions.Extensions"/> and read its state with
/// <see cref="ThreadProjection.GetExtensionState{TState}(ThreadEventExtension{TState})"/>.
/// </summary>
/// <remarks>
/// The state is read and written on the projection's thread only (an <see cref="AgentThread"/>'s dispatcher). It may be
/// immutable, with <c>Reduce</c> returning a new value, or mutable, changed in place and returned as is: a projection
/// reports <see cref="ThreadStateChanges.Extensions"/> whenever <c>Reduce</c> ran. Mutable state must start from
/// <see cref="ThreadEventExtension{TState}(string, Func{TState})"/>, so <see cref="ThreadProjection.Reset"/> and
/// rehydration start again from a fresh value and two projections never share one.
/// </remarks>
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

    internal abstract object? CreateInitial();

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
/// <typeparam name="TState">The state: immutable, or mutable when made fresh by a factory.</typeparam>
public abstract class ThreadEventExtension<TState> : ThreadEventExtension
{
    private readonly Func<TState>? _createInitialState;

    /// <summary>Creates an extension whose state starts as one value; use it for immutable state.</summary>
    /// <param name="key">The key the state is kept under.</param>
    /// <param name="initialState">The state before any event.</param>
    /// <remarks>
    /// Every projection and every reset starts from this one value, so it must not be changed in place: for state
    /// changed in place, pass a factory, <c>() =&gt; new()</c>.
    /// </remarks>
    [OverloadResolutionPriority(1)] // So ("key", new()) means the value, not a factory.
    protected ThreadEventExtension(string key, TState initialState) : base(key) => InitialState = initialState;

    /// <summary>
    /// Creates an extension whose state starts from a fresh value for each projection and each reset; use it for state
    /// changed in place.
    /// </summary>
    /// <param name="key">The key the state is kept under.</param>
    /// <param name="createInitialState">Makes the state before any event.</param>
    protected ThreadEventExtension(string key, Func<TState> createInitialState) : base(key)
    {
        ArgumentNullException.ThrowIfNull(createInitialState);
        _createInitialState = createInitialState;
        InitialState = createInitialState();
    }

    /// <summary>The state before any event. With a factory, one value it made; projections each get their own.</summary>
    public TState InitialState { get; }

    /// <inheritdoc />
    public override Type StateType => typeof(TState);

    internal override object? CreateInitial() => _createInitialState is { } create ? create() : InitialState;

    /// <summary>Which events reach <see cref="Reduce"/>. Defaults to every event.</summary>
    /// <param name="event">The event.</param>
    public virtual bool Matches(AgentEvent @event) => true;

    /// <summary>
    /// Returns the state after <paramref name="event"/>: a new value, or <paramref name="state"/> changed in place or
    /// unchanged. Write the extension's rows and claims through <paramref name="context"/>.
    /// </summary>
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
