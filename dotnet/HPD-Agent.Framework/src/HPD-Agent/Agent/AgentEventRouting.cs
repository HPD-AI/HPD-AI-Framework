using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using HPD.Events;

namespace HPD.Agent;

/// <summary>Selects threads relative to an anchor for an agent event subscription.</summary>
public enum AgentEventHierarchy
{
    /// <summary>Only the exact anchor thread.</summary>
    ExactThread = 0,
    /// <summary>Only direct children of the anchor; the anchor and grandchildren are excluded.</summary>
    DirectChildren = 1,
    /// <summary>The anchor and its direct children; deeper descendants are excluded.</summary>
    ThreadAndDirectChildren = 2,
    /// <summary>All transitive descendants, excluding the anchor and all sibling branches.</summary>
    Descendants = 3,
    /// <summary>The anchor and all transitive descendants rooted beneath it; sibling branches are excluded.</summary>
    ThreadAndDescendants = 4
}

/// <summary>Serializable attribution for one thread-routed agent event delivery.</summary>
/// <param name="Origin">The thread that originally emitted the event.</param>
/// <param name="Path">The root-to-origin thread path, including <paramref name="Origin"/> as its final element.</param>
/// <param name="ThreadExecutionId">The originating execution when the event belongs to a running turn.</param>
public sealed record AgentEventRoute(
    ThreadKey Origin,
    IReadOnlyList<ThreadKey> Path,
    string? ThreadExecutionId);

/// <summary>Pairs an agent event with its immutable thread route.</summary>
/// <param name="Event">The domain event delivered to the observer.</param>
/// <param name="Route">Immutable thread attribution retained across coordinator bridges.</param>
public sealed record AgentEventDelivery(AgentEvent Event, AgentEventRoute Route);

internal sealed class AgentEventRouteDescriptor : EventRouteDescriptor
{
    internal AgentEventRouteDescriptor(ThreadKey origin, ImmutableArray<ThreadKey> path, string? executionId)
    {
        if (string.IsNullOrWhiteSpace(origin.SessionId) || string.IsNullOrWhiteSpace(origin.ThreadId) ||
            path.IsDefaultOrEmpty || path[^1] != origin || path.Distinct().Count() != path.Length ||
            path.Any(key => string.IsNullOrWhiteSpace(key.SessionId) || string.IsNullOrWhiteSpace(key.ThreadId)))
            throw new InvalidOperationException("Agent event route is invalid.");
        Origin = origin;
        Path = path;
        ThreadExecutionId = executionId;
    }

    internal ThreadKey Origin { get; }
    internal ImmutableArray<ThreadKey> Path { get; }
    internal string? ThreadExecutionId { get; }
    internal AgentEventRoute ToPublic() => new(Origin, Path, ThreadExecutionId);
}

internal static class AgentEventRoutes
{
    private static readonly ConditionalWeakTable<IEventCoordinator, ResolverBinding> Bindings = new();

    internal static void Initialize(IEventCoordinator coordinator) =>
        Bindings.GetValue(coordinator, static _ => new ResolverBinding(new AgentEventLineageResolver()));

    internal static void AttachCoordinator(IEventCoordinator coordinator, IEventCoordinator parent)
    {
        ArgumentNullException.ThrowIfNull(coordinator);
        ArgumentNullException.ThrowIfNull(parent);
        Binding(coordinator).Follow(Binding(parent));
    }

    internal static void RegisterChild(IEventCoordinator coordinator, ThreadKey child, ThreadKey parent)
    {
        ArgumentNullException.ThrowIfNull(coordinator);
        Validate(child, nameof(child));
        Validate(parent, nameof(parent));
        GetResolver(coordinator).RegisterChild(child, parent);
    }

    /// <summary>
    /// Routes a thread beneath its stored parent, and each ancestor beneath its own, so live events follow the same
    /// path replay reads from the store. Each thread is read once; a thread not yet stored is read again next time.
    /// </summary>
    internal static async ValueTask LoadStoredLineageAsync(
        IEventCoordinator coordinator,
        ISessionStore store,
        ThreadKey thread,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(coordinator);
        ArgumentNullException.ThrowIfNull(store);
        Validate(thread, nameof(thread));
        var resolver = GetResolver(coordinator);
        var current = thread;
        while (!resolver.IsKnown(current))
        {
            if (await store.GetThreadAsync(current, cancellationToken).ConfigureAwait(false) is not { } descriptor)
                return;
            if (descriptor.Parent is not { } parent)
            {
                resolver.MarkKnown(current);
                return;
            }
            resolver.RegisterChild(current, parent);
            current = parent;
        }
    }

    /// <summary>Drops what live routing knows of a deleted thread, so a new thread with its ID starts fresh.</summary>
    internal static void Forget(IEventCoordinator coordinator, ThreadKey thread)
    {
        ArgumentNullException.ThrowIfNull(coordinator);
        GetResolver(coordinator).Forget(thread);
    }

    /// <summary>
    /// Applies a run's scope to one of its executions until the returned registration is disposed. The registration
    /// is shared by every agent of one runtime, so events from any of them follow it.
    /// </summary>
    internal static IDisposable? EnterExecution(IEventCoordinator coordinator, AgentRunScope? scope, string? executionId)
    {
        ArgumentNullException.ThrowIfNull(coordinator);
        if (scope is null || string.IsNullOrWhiteSpace(executionId))
            return null;
        var resolver = GetResolver(coordinator);
        resolver.SetScope(executionId, scope);
        return new ExecutionScopeRegistration(resolver, executionId);
    }

    internal static AgentRunScope? ScopeOf(IEventCoordinator coordinator, string? executionId) =>
        GetResolver(coordinator).ScopeOf(executionId);

    /// <summary>Stamps the labels of the event's execution on it, when it has none of its own.</summary>
    internal static TEvent Label<TEvent>(IEventCoordinator coordinator, TEvent evt)
        where TEvent : AgentEvent =>
        evt.Labels is null && ScopeOf(coordinator, evt.ThreadExecutionId)?.Labels is { } labels
            ? (TEvent)(evt with { Labels = labels })
            : evt;

    private sealed class ExecutionScopeRegistration(AgentEventLineageResolver resolver, string executionId) : IDisposable
    {
        public void Dispose() => resolver.RemoveScope(executionId);
    }

    internal static ThreadKey? ValidateParentPair(string? parentSessionId, string? parentThreadId)
    {
        var hasSession = !string.IsNullOrWhiteSpace(parentSessionId);
        var hasThread = !string.IsNullOrWhiteSpace(parentThreadId);
        if (hasSession != hasThread)
            throw new InvalidOperationException("Runtime thread lineage requires both parent session and parent thread identifiers.");
        return hasSession ? new ThreadKey(parentSessionId!, parentThreadId!) : null;
    }

    private static void Validate(ThreadKey key, string parameterName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key.SessionId, parameterName);
        ArgumentException.ThrowIfNullOrWhiteSpace(key.ThreadId, parameterName);
    }

    internal static AgentEventRouteDescriptor? Create(IEventCoordinator coordinator, AgentEvent evt)
    {
        ArgumentNullException.ThrowIfNull(coordinator);
        if (string.IsNullOrWhiteSpace(evt.SessionId) || string.IsNullOrWhiteSpace(evt.ThreadId))
            return null;
        var origin = new ThreadKey(evt.SessionId, evt.ThreadId);
        return new AgentEventRouteDescriptor(
            origin, GetResolver(coordinator).Resolve(origin, evt.ThreadExecutionId), evt.ThreadExecutionId);
    }

    internal static async ValueTask<AgentEventRouteDescriptor> CreateFromStoreAsync(
        ISessionStore store,
        AgentEvent evt,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(store);
        if (string.IsNullOrWhiteSpace(evt.SessionId) || string.IsNullOrWhiteSpace(evt.ThreadId))
            throw new InvalidOperationException("A keyed delivery requires complete thread attribution.");
        var origin = new ThreadKey(evt.SessionId, evt.ThreadId);
        var reversed = new List<ThreadKey> { origin };
        var seen = new HashSet<ThreadKey> { origin };
        var current = origin;
        while (await store.GetThreadAsync(current, cancellationToken).ConfigureAwait(false) is { } descriptor &&
            descriptor.Parent is { } parent)
        {
            if (!seen.Add(parent))
                throw new InvalidOperationException("A cycle was detected in persisted runtime thread lineage.");
            reversed.Add(parent);
            current = parent;
        }
        reversed.Reverse();
        return new AgentEventRouteDescriptor(origin, [.. reversed], evt.ThreadExecutionId);
    }

    /// <summary>A lossless inbox of the scope's live events, for an observation that replays first.</summary>
    internal static DeliveryInbox<AgentEventDelivery> CreateDeliveryInbox(
        HPD.Events.Core.EventCoordinator coordinator,
        ThreadSetScope scope) =>
        coordinator.CreateProjectedDeliveryInbox<AgentEvent, AgentEventDelivery>(
            EventOwnerScope.AllOwners,
            scope.CreatePolicy(),
            AgentDeliveryProjector.Instance,
            // A reader that falls behind ends its own observation instead of stalling every publisher (D4).
            EventInboxOptions.Deterministic() with { FaultWhenFull = true });

    private static ResolverBinding Binding(IEventCoordinator coordinator) =>
        Bindings.GetValue(coordinator, static _ => new ResolverBinding(new AgentEventLineageResolver()));

    private static AgentEventLineageResolver GetResolver(IEventCoordinator coordinator) => Binding(coordinator).Resolver;

    // An attached coordinator follows its parent rather than copying the parent's resolver, so a coordinator attached
    // to an agent before the agent is attached to its runtime still reaches the runtime's.
    private sealed class ResolverBinding(AgentEventLineageResolver own)
    {
        private ResolverBinding? _parent;

        internal AgentEventLineageResolver Resolver => Volatile.Read(ref _parent) is { } parent ? parent.Resolver : own;

        internal void Follow(ResolverBinding parent)
        {
            for (var current = parent; current is not null; current = Volatile.Read(ref current._parent))
            {
                if (ReferenceEquals(current, this))
                    return;
            }
            Volatile.Write(ref _parent, parent);
        }
    }
}

internal sealed class AgentEventLineageResolver
{
    private readonly object _gate = new();
    private readonly Dictionary<ThreadKey, ThreadKey> _parents = [];
    private readonly HashSet<ThreadKey> _roots = [];
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, AgentRunScope> _scopes =
        new(StringComparer.Ordinal);

    internal void SetScope(string executionId, AgentRunScope scope) => _scopes[executionId] = scope;

    internal void RemoveScope(string executionId) => _scopes.TryRemove(executionId, out _);

    internal AgentRunScope? ScopeOf(string? executionId) =>
        executionId is not null && _scopes.TryGetValue(executionId, out var scope) ? scope : null;

    /// <summary>The thread's path, beneath the event root of the execution when it has one.</summary>
    internal ImmutableArray<ThreadKey> Resolve(ThreadKey origin, string? executionId)
    {
        var path = Resolve(origin);
        if (ScopeOf(executionId)?.EventRoot is not { } root || path.Contains(root))
            return path;
        return [.. Resolve(root).Where(key => !path.Contains(key)), .. path];
    }

    internal void RegisterChild(ThreadKey child, ThreadKey parent)
    {
        lock (_gate)
        {
            if (child == parent)
                throw new InvalidOperationException("A thread cannot be its own runtime parent.");
            var cursor = parent;
            var visited = new HashSet<ThreadKey> { child };
            while (true)
            {
                if (!visited.Add(cursor))
                    throw new InvalidOperationException("Registering this runtime parent would create a thread lineage cycle.");
                if (!_parents.TryGetValue(cursor, out cursor))
                    break;
            }
            if (_parents.TryGetValue(child, out var existing) && existing != parent)
                throw new InvalidOperationException("A child thread already has a different runtime parent.");
            _parents[child] = parent;
        }
    }

    /// <summary>Whether the thread's parent, or that it has none, is already known.</summary>
    internal bool IsKnown(ThreadKey thread)
    {
        lock (_gate)
            return _parents.ContainsKey(thread) || _roots.Contains(thread);
    }

    /// <summary>Records that the thread has no parent.</summary>
    internal void MarkKnown(ThreadKey thread)
    {
        lock (_gate)
            _roots.Add(thread);
    }

    internal void Forget(ThreadKey thread)
    {
        lock (_gate)
        {
            _parents.Remove(thread);
            _roots.Remove(thread);
        }
    }

    internal ImmutableArray<ThreadKey> Resolve(ThreadKey origin)
    {
        lock (_gate)
        {
            var reversed = new List<ThreadKey> { origin };
            var seen = new HashSet<ThreadKey> { origin };
            var current = origin;
            while (_parents.TryGetValue(current, out var parent))
            {
                if (!seen.Add(parent))
                    throw new InvalidOperationException("A cycle was detected in runtime thread lineage.");
                reversed.Add(parent);
                current = parent;
            }
            reversed.Reverse();
            return [.. reversed];
        }
    }
}

internal sealed class AgentHierarchyDeliveryPolicy(ThreadKey anchor, AgentEventHierarchy hierarchy)
    : IEventDeliveryPolicy
{
    public bool Includes(in EventDeliveryContext context) =>
        context.Route is AgentEventRouteDescriptor route && Includes(route.Path, anchor, hierarchy);

    /// <summary>Whether a thread with this root-to-origin path is in the hierarchy selected beneath the anchor.</summary>
    internal static bool Includes(IReadOnlyList<ThreadKey> path, ThreadKey anchor, AgentEventHierarchy hierarchy)
    {
        var index = -1;
        for (var i = 0; i < path.Count; i++)
        {
            if (path[i] == anchor)
            {
                index = i;
                break;
            }
        }
        if (index < 0)
            return false;
        var depth = path.Count - index - 1;
        return hierarchy switch
        {
            AgentEventHierarchy.ExactThread => depth == 0,
            AgentEventHierarchy.DirectChildren => depth == 1,
            AgentEventHierarchy.ThreadAndDirectChildren => depth <= 1,
            AgentEventHierarchy.Descendants => depth >= 1,
            AgentEventHierarchy.ThreadAndDescendants => depth >= 0,
            _ => throw new ArgumentOutOfRangeException(nameof(hierarchy), hierarchy, "Unknown agent event hierarchy.")
        };
    }
}

/// <summary>Includes every event that comes from a thread of one session.</summary>
internal sealed class AgentSessionDeliveryPolicy(string sessionId) : IEventDeliveryPolicy
{
    public bool Includes(in EventDeliveryContext context) =>
        context.Route is AgentEventRouteDescriptor route &&
        string.Equals(route.Origin.SessionId, sessionId, StringComparison.Ordinal);
}

internal sealed class AgentDeliveryProjector : IEventDeliveryProjector<AgentEvent, AgentEventDelivery>
{
    internal static AgentDeliveryProjector Instance { get; } = new();
    public AgentEventDelivery Project(AgentEvent evt, in EventDeliveryContext context)
    {
        if (context.Route is not AgentEventRouteDescriptor route)
            throw new InvalidOperationException("A keyed agent delivery requires a thread route.");
        return new AgentEventDelivery(evt, route.ToPublic());
    }
}
