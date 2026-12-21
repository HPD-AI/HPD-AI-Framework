using Microsoft.Extensions.Logging;

namespace HPD.Agent;

// Delivery of notifications into the runtime: joining a running turn, starting one, keeping a notification for the thread's
// next turn, coalescing, and what happens to a notification its turn left unread. AgentNotificationDispatcher decides whether
// a notification is delivered; this decides where it goes.
internal sealed partial class Agent
{
    // Per thread, under _runtimeLock: NextTurn notifications waiting for a turn, and the coalescing notifications not yet given
    // to the model. In memory only; cleared when the runtime stops.
    private readonly Dictionary<(string SessionId, string ThreadId), NotificationThreadState> _notificationThreads = new();

    private sealed class NotificationThreadState
    {
        /// <summary>NextTurn notifications kept while no turn of the thread accepts input, in arrival order.</summary>
        internal List<AgentNotificationInputEvent> Pending { get; } = [];

        /// <summary>Per key, the newest coalescing notification not yet delivered (pending or waiting in a turn).</summary>
        internal Dictionary<string, AgentNotification> Coalescing { get; } = new(StringComparer.Ordinal);

        /// <summary>Notifications a newer one replaced while they waited in a turn's continuations: never delivered.</summary>
        internal HashSet<string> Superseded { get; } = new(StringComparer.Ordinal);

        internal bool IsEmpty => Pending.Count == 0 && Coalescing.Count == 0 && Superseded.Count == 0;
    }

    /// <summary>The runtime side of one run's notification dispatcher.</summary>
    private sealed class RuntimeNotificationTarget(Agent agent, AgentWorkScheduler scheduler) : IAgentNotificationTarget
    {
        public PreparedAgentWorkAdmission PrepareStartTurn(
            AgentNotificationInputEvent input,
            ICollection<AgentNotification> replaced) =>
            agent.PrepareStartTurnNotification(input, scheduler, replaced);

        public AgentNotificationOfferOutcome Offer(
            AgentNotificationInputEvent input,
            ICollection<AgentNotification> replaced) =>
            agent.OfferNotification(input, replaced);
    }

    // StartTurn: joins the thread's running turn when it accepts input, otherwise queues work that starts a turn (as an
    // operation notification always did). The admission is authorized as work either way, as it may become a turn.
    private PreparedAgentWorkAdmission PrepareStartTurnNotification(
        AgentNotificationInputEvent input,
        AgentWorkScheduler scheduler,
        ICollection<AgentNotification> replaced)
    {
        var admitted = (AgentNotificationInputEvent)AuthorizeWorkIdentity(
            CaptureInput(input),
            _inputDispatcher.GetRegistration(input.GetType()));
        var continuation = AgentNotificationDispatcher.ToNotificationTurnInput(admitted);

        return scheduler.Prepare(
            admitted,
            tryCommitToActiveTurn: () =>
            {
                // Runs under _runtimeLock (the scheduler's gate).
                var joined = TryJoinActiveTurn(admitted, continuation.Messages, admitted.Scope);
                // Work that starts a turn cannot be taken back, so only a joined notification can be replaced later.
                TrackCoalescing(admitted, replaced, register: joined);
                return joined;
            });
    }

    // NextTurn or Drop: joins the thread's running turn when it accepts input; otherwise NextTurn is kept for the thread and
    // Drop is not taken. Neither ever starts a turn.
    private AgentNotificationOfferOutcome OfferNotification(
        AgentNotificationInputEvent input,
        ICollection<AgentNotification> replaced)
    {
        ArgumentNullException.ThrowIfNull(input);
        var messages = AgentNotificationDispatcher.ToNotificationTurnInput(input).Messages;
        lock (_runtimeLock)
        {
            AgentNotificationOfferOutcome outcome;
            if (TryJoinActiveTurn(input, messages, input.Scope))
            {
                outcome = AgentNotificationOfferOutcome.Joined;
            }
            else if (input.Notifications.All(static n => n.Delivery.WhenIdle == AgentNotificationWhenIdle.NextTurn))
            {
                NotificationStateFor(RuntimeThreadOf(input)).Pending.Add(input);
                outcome = AgentNotificationOfferOutcome.Pending;
            }
            else
            {
                return AgentNotificationOfferOutcome.Dropped;
            }

            TrackCoalescing(input, replaced, register: true);
            return outcome;
        }
    }

    // Callers hold _runtimeLock.
    private bool TryJoinActiveTurn(
        AgentNotificationInputEvent input,
        IReadOnlyList<Microsoft.Extensions.AI.ChatMessage> messages,
        AgentRunScope? scope)
    {
        var activeInput = ActiveInputFor(input.SessionId, input.ThreadId);
        if (activeInput is null || !CanJoin(activeInput) ||
            !string.Equals(activeInput.Input.SessionId, input.SessionId, StringComparison.Ordinal) ||
            !string.Equals(activeInput.Input.ThreadId, input.ThreadId, StringComparison.Ordinal))
        {
            return false;
        }

        return activeInput.Continuations.Writer.TryWrite(
            new AcceptedTurnContinuation(messages, input.ClientInputId, scope, input));
    }

    // Callers hold _runtimeLock. A newer coalescing notification replaces the older one of its key that is not yet delivered:
    // a pending one is taken out, one waiting in a turn is marked so the turn skips it.
    private void TrackCoalescing(
        AgentNotificationInputEvent input,
        ICollection<AgentNotification> replaced,
        bool register)
    {
        var thread = RuntimeThreadOf(input);
        foreach (var notification in input.Notifications)
        {
            if (!notification.Delivery.Coalesce)
                continue;
            var key = AgentNotificationDispatcher.KeyOf(notification);
            if (!_notificationThreads.TryGetValue(thread, out var state))
            {
                if (!register)
                    continue;
                state = NotificationStateFor(thread);
            }

            if (state.Coalescing.Remove(key, out var older) &&
                !string.Equals(older.NotificationId, notification.NotificationId, StringComparison.Ordinal))
            {
                if (!RemovePending(state, older.NotificationId))
                    state.Superseded.Add(older.NotificationId);
                replaced.Add(older);
            }
            if (register)
                state.Coalescing[key] = notification;
        }
        ForgetIfEmpty(thread);
    }

    // Callers hold _runtimeLock. Hands the thread's pending notifications to its turn that just started, so the first
    // iteration's drain gives them to the model before its first model call. A turn that cannot take input leaves them pending.
    private void DeliverPendingNotifications(ActiveRuntimeInput activeInput)
    {
        var thread = RuntimeThreadOf(activeInput.Input);
        if (!_notificationThreads.TryGetValue(thread, out var state) || state.Pending.Count == 0 || !CanJoin(activeInput))
            return;

        var pending = state.Pending.ToArray();
        state.Pending.Clear();
        foreach (var input in pending)
        {
            var messages = AgentNotificationDispatcher.ToNotificationTurnInput(input).Messages;
            if (!activeInput.Continuations.Writer.TryWrite(
                    new AcceptedTurnContinuation(messages, input.ClientInputId, input.Scope, input)))
            {
                state.Pending.Add(input);
            }
        }
    }

    /// <summary>
    /// The notifications of <paramref name="input"/> still to give the model, claimed: a replaced one is skipped, and a
    /// delivered coalescing one can no longer be replaced.
    /// </summary>
    private IReadOnlyList<AgentNotification> ClaimNotificationsForDelivery(AgentNotificationInputEvent input)
    {
        lock (_runtimeLock)
        {
            var thread = RuntimeThreadOf(input);
            if (!_notificationThreads.TryGetValue(thread, out var state))
                return input.Notifications;

            var deliver = new List<AgentNotification>(input.Notifications.Count);
            foreach (var notification in input.Notifications)
            {
                if (state.Superseded.Remove(notification.NotificationId))
                    continue;
                ReleaseCoalescing(state, notification);
                deliver.Add(notification);
            }
            ForgetIfEmpty(thread);
            return deliver.Count == input.Notifications.Count ? input.Notifications : deliver;
        }
    }

    /// <summary>
    /// Settles notifications a turn accepted and never read, after it ended: the ones that start a turn when idle are returned
    /// to be resubmitted, as before; a <see cref="AgentNotificationWhenIdle.NextTurn"/> one is pending for the thread again; a
    /// <see cref="AgentNotificationWhenIdle.Drop"/> one is suppressed as <c>idle-dropped</c>; a replaced one is forgotten.
    /// </summary>
    private List<AgentNotificationInputEvent> SettleUnreadNotifications(IEnumerable<AgentNotificationInputEvent> unread)
    {
        var startTurn = new List<AgentNotificationInputEvent>();
        var dropped = new List<(AgentNotification Notification, AgentNotificationInputEvent Input)>();
        AgentNotificationDispatcher? dispatcher;
        lock (_runtimeLock)
        {
            dispatcher = _runtimeNotificationDispatcher;
            foreach (var input in unread)
            {
                var thread = RuntimeThreadOf(input);
                _notificationThreads.TryGetValue(thread, out var state);
                var live = input.Notifications
                    .Where(notification => state is null || !state.Superseded.Remove(notification.NotificationId))
                    .ToArray();

                var starting = live.Where(static n => n.Delivery.WhenIdle == AgentNotificationWhenIdle.StartTurn).ToArray();
                if (starting.Length > 0)
                {
                    if (state is not null)
                        foreach (var notification in starting) ReleaseCoalescing(state, notification);
                    startTurn.Add(starting.Length == input.Notifications.Count ? input : input with { Notifications = starting });
                }

                var waiting = live.Where(static n => n.Delivery.WhenIdle == AgentNotificationWhenIdle.NextTurn).ToArray();
                if (waiting.Length > 0)
                {
                    var next = waiting.Length == input.Notifications.Count ? input : input with { Notifications = waiting };
                    var messages = AgentNotificationDispatcher.ToNotificationTurnInput(next).Messages;
                    if (!TryJoinActiveTurn(next, messages, next.Scope))
                        NotificationStateFor(thread).Pending.Add(next);
                }

                foreach (var notification in live.Where(static n => n.Delivery.WhenIdle == AgentNotificationWhenIdle.Drop))
                {
                    if (state is not null)
                        ReleaseCoalescing(state, notification);
                    dropped.Add((notification, input));
                }
                ForgetIfEmpty(thread);
            }
        }

        if (dispatcher is not null)
        {
            foreach (var (notification, input) in dropped)
                _ = SuppressUnreadAsync(dispatcher, notification, input);
        }
        return startTurn;
    }

    private async Task SuppressUnreadAsync(
        AgentNotificationDispatcher dispatcher,
        AgentNotification notification,
        AgentNotificationInputEvent input)
    {
        try
        {
            await dispatcher.SuppressAsync(
                notification.Source,
                notification.NotificationId,
                AgentNotificationSuppressionReasons.IdleDropped,
                new AgentNotificationAddress(input.AgentId, input.SessionId, input.ThreadId, input.ThreadExecutionId))
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _agentLogger?.LogDebug(ex, "An unread dropped notification could not be reported for thread {ThreadId}.", input.ThreadId);
        }
    }

    // Callers hold _runtimeLock.
    private NotificationThreadState NotificationStateFor((string SessionId, string ThreadId) thread)
    {
        if (!_notificationThreads.TryGetValue(thread, out var state))
        {
            state = new NotificationThreadState();
            _notificationThreads.Add(thread, state);
        }
        return state;
    }

    // Callers hold _runtimeLock.
    private void ForgetIfEmpty((string SessionId, string ThreadId) thread)
    {
        if (_notificationThreads.TryGetValue(thread, out var state) && state.IsEmpty)
            _notificationThreads.Remove(thread);
    }

    private static void ReleaseCoalescing(NotificationThreadState state, AgentNotification notification)
    {
        if (!notification.Delivery.Coalesce)
            return;
        var key = AgentNotificationDispatcher.KeyOf(notification);
        if (state.Coalescing.TryGetValue(key, out var current) &&
            string.Equals(current.NotificationId, notification.NotificationId, StringComparison.Ordinal))
        {
            state.Coalescing.Remove(key);
        }
    }

    private static bool RemovePending(NotificationThreadState state, string notificationId)
    {
        for (var i = 0; i < state.Pending.Count; i++)
        {
            var input = state.Pending[i];
            if (!input.Notifications.Any(n => string.Equals(n.NotificationId, notificationId, StringComparison.Ordinal)))
                continue;
            var rest = input.Notifications
                .Where(n => !string.Equals(n.NotificationId, notificationId, StringComparison.Ordinal))
                .ToArray();
            if (rest.Length == 0)
                state.Pending.RemoveAt(i);
            else
                state.Pending[i] = input with { Notifications = rest };
            return true;
        }
        return false;
    }
}
