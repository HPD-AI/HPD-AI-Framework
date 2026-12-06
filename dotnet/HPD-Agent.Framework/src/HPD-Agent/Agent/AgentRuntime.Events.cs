using HPD.Events.Struct;
using Microsoft.Extensions.Logging;

namespace HPD.Agent;

// Observation: push and pull subscriptions to the runtime's events.
public sealed partial class AgentRuntime
{
    // Live observation has one verb. Passing a handler pushes events to it; omitting the handler
    // returns an eagerly subscribed, bounded inbox the caller reads. Both shapes take the same
    // scope: all same-owner events, one exact thread, a thread hierarchy, or a session.
    // Observe adds replay from a cursor before the live events.

    /// <summary>Pushes same-owner events to <paramref name="handler"/>, including threadless events but excluding independently owned descendants.</summary>
    /// <remarks>The callback runs on a subscriber pump in delivery order; publication does not await it. Disposal stops observation without stopping execution or bubbling.</remarks>
    public IDisposable Subscribe<TEvent>(Func<TEvent, ValueTask> handler)
        where TEvent : AgentEvent
    {
        ArgumentNullException.ThrowIfNull(handler);
        return _eventCoordinator.Subscribe(handler);
    }

    /// <summary>Pushes events whose complete session/thread key equals <paramref name="thread"/> to <paramref name="handler"/>.</summary>
    /// <remarks>Threadless and descendant events are excluded. Disposal affects observation only.</remarks>
    public IDisposable Subscribe<TEvent>(ThreadKey thread, Func<TEvent, ValueTask> handler)
        where TEvent : AgentEvent =>
        Subscribe(thread, AgentEventHierarchy.ExactThread, handler);

    /// <summary>Pushes events in the selected hierarchy rooted at <paramref name="anchor"/> to <paramref name="handler"/>.</summary>
    /// <remarks>Matching uses the complete session/thread key, is transitive where selected, and excludes sibling branches. Live child events keep their own journal identity. Disposal affects observation only.</remarks>
    public IDisposable Subscribe<TEvent>(ThreadKey anchor, AgentEventHierarchy hierarchy, Func<TEvent, ValueTask> handler)
        where TEvent : AgentEvent
    {
        ArgumentNullException.ThrowIfNull(handler);
        ValidateThreadKey(anchor);
        return _eventCoordinator.Subscribe(handler, CreateHierarchyOptions(anchor, hierarchy));
    }

    /// <summary>Pushes events from every thread of <paramref name="sessionId"/> to <paramref name="handler"/>.</summary>
    /// <remarks>Events of threads created later in the session are included; threadless events are not. Disposal affects observation only.</remarks>
    public IDisposable Subscribe<TEvent>(string sessionId, Func<TEvent, ValueTask> handler)
        where TEvent : AgentEvent
    {
        ArgumentNullException.ThrowIfNull(handler);
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        return _eventCoordinator.Subscribe(handler, new HPD.Events.EventSubscriptionOptions
        {
            OwnerScope = HPD.Events.EventOwnerScope.AllOwners,
            DeliveryPolicy = new AgentSessionDeliveryPolicy(sessionId)
        });
    }

    /// <summary>Pushes same-owner events to a synchronous <paramref name="handler"/>.</summary>
    /// <remarks>Threadless same-owner events are included and independently owned descendants are excluded. Publication does not await the action.</remarks>
    public IDisposable Subscribe<TEvent>(Action<TEvent> handler)
        where TEvent : AgentEvent
    {
        ArgumentNullException.ThrowIfNull(handler);
        return Subscribe<TEvent>(evt =>
        {
            handler(evt);
            return ValueTask.CompletedTask;
        });
    }

    /// <summary>Pushes events from exactly <paramref name="thread"/> to a synchronous <paramref name="handler"/>.</summary>
    /// <remarks>Threadless and descendant events are excluded. Publication does not await the action.</remarks>
    public IDisposable Subscribe<TEvent>(ThreadKey thread, Action<TEvent> handler)
        where TEvent : AgentEvent =>
        Subscribe(thread, AgentEventHierarchy.ExactThread, handler);

    /// <summary>Pushes events in the selected hierarchy to a synchronous <paramref name="handler"/>.</summary>
    /// <remarks>Transitive scopes exclude sibling branches and retain each origin's journal identity. Publication does not await the action.</remarks>
    public IDisposable Subscribe<TEvent>(ThreadKey anchor, AgentEventHierarchy hierarchy, Action<TEvent> handler)
        where TEvent : AgentEvent
    {
        ArgumentNullException.ThrowIfNull(handler);
        return Subscribe<TEvent>(anchor, hierarchy, evt =>
        {
            handler(evt);
            return ValueTask.CompletedTask;
        });
    }

    /// <summary>Pushes events from every thread of <paramref name="sessionId"/> to a synchronous <paramref name="handler"/>.</summary>
    /// <remarks>Threadless events are excluded. Publication does not await the action.</remarks>
    public IDisposable Subscribe<TEvent>(string sessionId, Action<TEvent> handler)
        where TEvent : AgentEvent
    {
        ArgumentNullException.ThrowIfNull(handler);
        return Subscribe<TEvent>(sessionId, evt =>
        {
            handler(evt);
            return ValueTask.CompletedTask;
        });
    }

    /// <summary>Returns a bounded inbox of same-owner events that the caller reads.</summary>
    /// <remarks>The inbox is subscribed when this method returns, so events emitted before the first read are retained within the inbox policy. Dispose it to stop observation; disposal never affects execution.</remarks>
    public HPD.Events.EventInbox<TEvent> Subscribe<TEvent>(HPD.Events.EventInboxOptions? options = null)
        where TEvent : AgentEvent =>
        _eventCoordinator.CreateInbox<TEvent>(options);

    /// <summary>Returns a bounded inbox of events from exactly <paramref name="thread"/>.</summary>
    /// <remarks>Threadless events and descendants are excluded. The inbox is subscribed when this method returns. Dispose it to stop observation.</remarks>
    public HPD.Events.EventInbox<TEvent> Subscribe<TEvent>(
        ThreadKey thread,
        HPD.Events.EventInboxOptions? options = null)
        where TEvent : AgentEvent =>
        Subscribe<TEvent>(thread, AgentEventHierarchy.ExactThread, options);

    /// <summary>Returns a bounded inbox of events in the selected hierarchy rooted at <paramref name="anchor"/>.</summary>
    /// <remarks>Transitive selections retain branch isolation and each event's own thread journal identity. Source order is retained per origin; no global sibling ordering is promised. The inbox is subscribed when this method returns.</remarks>
    public HPD.Events.EventInbox<TEvent> Subscribe<TEvent>(
        ThreadKey anchor,
        AgentEventHierarchy hierarchy,
        HPD.Events.EventInboxOptions? options = null)
        where TEvent : AgentEvent
    {
        ValidateThreadKey(anchor);
        ValidateHierarchy(hierarchy);
        if (_eventCoordinator is not HPD.Events.Core.EventCoordinator coordinator)
            throw new NotSupportedException("Routed agent inboxes require the built-in EventCoordinator.");
        return coordinator.CreateFilteredInbox<TEvent>(
            HPD.Events.EventOwnerScope.AllOwners,
            new AgentHierarchyDeliveryPolicy(anchor, hierarchy),
            options);
    }

    /// <summary>Returns a bounded inbox of events from every thread of <paramref name="sessionId"/>.</summary>
    /// <remarks>Threadless events are excluded. The inbox is subscribed when this method returns. Dispose it to stop observation.</remarks>
    public HPD.Events.EventInbox<TEvent> Subscribe<TEvent>(
        string sessionId,
        HPD.Events.EventInboxOptions? options = null)
        where TEvent : AgentEvent
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        return _eventCoordinator.CreateFilteredInbox<TEvent>(
            HPD.Events.EventOwnerScope.AllOwners,
            new AgentSessionDeliveryPolicy(sessionId),
            options);
    }

    /// <summary>Returns a bounded inbox of events in the selected hierarchy rooted at <paramref name="anchor"/>, each paired with its thread route.</summary>
    /// <remarks>Use this pull form when the reader needs each event's origin thread and root-to-origin path, for example to forward descendant events with their own journal identity. The inbox is subscribed when this method returns. Dispose it to stop observation; disposal never affects execution.</remarks>
    /// <param name="anchor">The exact thread or hierarchy root to observe.</param>
    /// <param name="hierarchy">The relative hierarchy included in the inbox.</param>
    /// <param name="options">The inbox capacity and delivery policy; null uses the default.</param>
    public HPD.Events.DeliveryInbox<AgentEventDelivery> Subscribe(
        ThreadKey anchor,
        AgentEventHierarchy hierarchy,
        HPD.Events.EventInboxOptions? options = null)
    {
        ValidateThreadKey(anchor);
        ValidateHierarchy(hierarchy);
        if (_eventCoordinator is not HPD.Events.Core.EventCoordinator coordinator)
            throw new NotSupportedException("Routed agent inboxes require the built-in EventCoordinator.");
        return coordinator.CreateProjectedDeliveryInbox<AgentEvent, AgentEventDelivery>(
            HPD.Events.EventOwnerScope.AllOwners,
            new AgentHierarchyDeliveryPolicy(anchor, hierarchy),
            AgentDeliveryProjector.Instance,
            options);
    }

    /// <summary>Returns a bounded inbox of events from every thread of <paramref name="sessionId"/>, each paired with its thread route.</summary>
    /// <remarks>Threadless events are excluded. The inbox is subscribed when this method returns. Dispose it to stop observation; disposal never affects execution.</remarks>
    /// <param name="sessionId">The session whose threads are observed.</param>
    /// <param name="options">The inbox capacity and delivery policy; null uses the default.</param>
    public HPD.Events.DeliveryInbox<AgentEventDelivery> Subscribe(
        string sessionId,
        HPD.Events.EventInboxOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        return _eventCoordinator.CreateProjectedDeliveryInbox<AgentEvent, AgentEventDelivery>(
            HPD.Events.EventOwnerScope.AllOwners,
            new AgentSessionDeliveryPolicy(sessionId),
            AgentDeliveryProjector.Instance,
            options);
    }

    /// <summary>
    /// Opens an observation of a session's threads or a thread hierarchy. Reading it replays the threads from a
    /// <see cref="ThreadSetCursor"/> and then follows their live events, with no event twice and none missed.
    /// </summary>
    /// <remarks>Live events are collected from the moment this returns. Dispose it to stop observation; disposal never affects execution.</remarks>
    /// <param name="scope">The threads to observe.</param>
    public ThreadSetObservation Observe(ThreadSetScope scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ThrowIfDisposed();
        return new ThreadSetObservation(
            SessionStore,
            scope,
            AgentEventRoutes.CreateDeliveryInbox(_eventCoordinator, scope));
    }

    /// <summary>Returns pending requests whose immutable routes match a selected thread hierarchy.</summary>
    /// <param name="anchor">The exact thread or hierarchy root to inspect.</param>
    /// <param name="hierarchy">The relative hierarchy included in the result.</param>
    public IReadOnlyList<HPD.Events.PendingRequestSnapshot> GetPendingRequests(
        ThreadKey anchor,
        AgentEventHierarchy hierarchy = AgentEventHierarchy.ExactThread)
    {
        ValidateThreadKey(anchor);
        ValidateHierarchy(hierarchy);
        var policy = new AgentHierarchyDeliveryPolicy(anchor, hierarchy);
        return _eventCoordinator.GetPendingRequests()
            .Where(snapshot => snapshot.Request is AgentEvent && policy.Includes(snapshot.Delivery))
            .ToArray();
    }

    /// <summary>Returns pending requests raised on any thread of <paramref name="sessionId"/>.</summary>
    /// <param name="sessionId">The session whose threads are inspected.</param>
    public IReadOnlyList<HPD.Events.PendingRequestSnapshot> GetPendingRequests(string sessionId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sessionId);
        var policy = new AgentSessionDeliveryPolicy(sessionId);
        return _eventCoordinator.GetPendingRequests()
            .Where(snapshot => snapshot.Request is AgentEvent && policy.Includes(snapshot.Delivery))
            .ToArray();
    }

    private static HPD.Events.EventSubscriptionOptions CreateHierarchyOptions(
        ThreadKey anchor,
        AgentEventHierarchy hierarchy)
    {
        ValidateHierarchy(hierarchy);
        return new HPD.Events.EventSubscriptionOptions
        {
            OwnerScope = HPD.Events.EventOwnerScope.AllOwners,
            DeliveryPolicy = new AgentHierarchyDeliveryPolicy(anchor, hierarchy)
        };
    }

    private static void ValidateHierarchy(AgentEventHierarchy hierarchy)
    {
        if (!Enum.IsDefined(hierarchy))
            throw new ArgumentOutOfRangeException(nameof(hierarchy), hierarchy, "Unknown agent event hierarchy.");
    }

    private static void ValidateThreadKey(ThreadKey thread)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(thread.SessionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(thread.ThreadId);
    }

    /// <summary>
    /// Registers a removable handler for a process-local struct event type published by any of the runtime's agents.
    /// The runtime owns the subscription pump; callers do not need to run the event coordinator.
    /// </summary>
    public IDisposable SubscribeStruct<TEvent>(Func<TEvent, ValueTask> handler)
        where TEvent : struct, AgentStructEvent
    {
        ArgumentNullException.ThrowIfNull(handler);

        var subscription = _structEvents.Route<TEvent>().Subscribe();
        var drainCts = new CancellationTokenSource();
        _ = Task.Run(async () =>
        {
            while (!drainCts.IsCancellationRequested)
            {
                try
                {
                    if (!subscription.TryRead(out var evt))
                    {
                        await Task.Delay(1, drainCts.Token).ConfigureAwait(false);
                        continue;
                    }

                    await handler(evt).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (drainCts.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    _logger?.LogError(ex,
                        "Runtime struct handler failed processing {EventType}",
                        typeof(TEvent).Name);
                }
            }
        }, drainCts.Token);
        var runtimeSubscription = new RuntimeStructHandlerSubscription(
            this,
            subscription,
            drainCts);

        lock (_structHandlerLock)
        {
            _structHandlerSubscriptions.Add(runtimeSubscription);
        }

        return runtimeSubscription;
    }

    /// <summary>
    /// Registers a removable handler for a process-local struct event type published by any of the runtime's agents.
    /// The runtime owns the subscription pump; callers do not need to run the event coordinator.
    /// </summary>
    public IDisposable SubscribeStruct<TEvent>(Action<TEvent> handler)
        where TEvent : struct, AgentStructEvent
    {
        ArgumentNullException.ThrowIfNull(handler);
        return SubscribeStruct<TEvent>(evt =>
        {
            handler(evt);
            return ValueTask.CompletedTask;
        });
    }

    private readonly object _structHandlerLock = new();
    private readonly List<RuntimeStructHandlerSubscription> _structHandlerSubscriptions = new();

    private sealed class RuntimeStructHandlerSubscription(
        AgentRuntime runtime,
        IDisposable innerSubscription,
        CancellationTokenSource drainCts) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            innerSubscription.Dispose();
            drainCts.Cancel();
            drainCts.Dispose();
            runtime.RemoveStructHandlerSubscription(this);
        }
    }

    private void RemoveStructHandlerSubscription(RuntimeStructHandlerSubscription subscription)
    {
        lock (_structHandlerLock)
        {
            _structHandlerSubscriptions.Remove(subscription);
        }
    }
}
