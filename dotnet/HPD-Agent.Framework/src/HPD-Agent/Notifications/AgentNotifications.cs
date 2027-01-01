using System.Text.Json.Serialization;
using Microsoft.Extensions.AI;

namespace HPD.Agent;

/// <summary>
/// Something that happened outside the conversation, told to the model at the next safe point of a turn of its thread.
/// Every source (background operations, tool harnesses and their middleware) produces this one record, and every one goes
/// through the same dispatcher, input event, delivery path and rendering.
/// </summary>
public sealed record AgentNotification
{
    /// <summary>Gets the unique notification identifier.</summary>
    public required string NotificationId { get; init; }
    /// <summary>Gets where the notification came from.</summary>
    public required AgentNotificationSource Source { get; init; }
    /// <summary>
    /// Gets a short summary for UIs and events (at most 4096 characters, cut at a character boundary). It is not what the
    /// model is given when <see cref="Result"/> is present: it is never presented as the result.
    /// </summary>
    public string? Summary { get; init; }
    /// <summary>
    /// Gets what the model is given, whole, in the form a foreground tool result takes (text as text, JSON as JSON, images as
    /// content parts). A notification without one gives the model its <see cref="Summary"/>.
    /// </summary>
    public ToolResultPayload? Result { get; init; }
    /// <summary>Gets the delivery rules: deduplication, interval, coalescing, the final-once rule and what happens while idle.</summary>
    public AgentNotificationDelivery Delivery { get; init; } = new();
}

/// <summary>
/// Where a notification came from. A closed union: <see cref="OperationNotificationSource"/>,
/// <see cref="HarnessNotificationSource"/> or <see cref="EnvironmentNotificationSource"/>; a new case is a deliberate addition.
/// </summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "source", IgnoreUnrecognizedTypeDiscriminators = false)]
[JsonDerivedType(typeof(OperationNotificationSource), "operation")]
[JsonDerivedType(typeof(HarnessNotificationSource), "harness")]
[JsonDerivedType(typeof(EnvironmentNotificationSource), "environment")]
public abstract record AgentNotificationSource
{
    private protected AgentNotificationSource()
    {
    }

    /// <summary>A background operation changed state.</summary>
    /// <param name="operationId">The authoritative operation identifier.</param>
    /// <param name="name">The stable operation name.</param>
    /// <param name="status">The lowercase provider status, such as <c>completed</c>.</param>
    public static OperationNotificationSource ForOperation(string operationId, string name, string status) =>
        new(operationId, name, status);

    /// <summary>A tool harness or its middleware has something to tell the model, such as <c>(computer, desktop)</c>.</summary>
    /// <param name="harness">The harness that reports.</param>
    /// <param name="topic">What the report is about, within the harness.</param>
    public static HarnessNotificationSource ForHarness(string harness, string topic) => new(harness, topic);

    /// <summary>The key notifications of this source share when the delivery names none.</summary>
    internal abstract string DefaultDeduplicationKey { get; }

    /// <summary>The wire name of the case, also the <c>source</c> argument of the rendered call.</summary>
    internal abstract string Kind { get; }

    /// <summary>The attributes of the notification's label after <c>source</c>.</summary>
    internal abstract IEnumerable<KeyValuePair<string, string>> LabelAttributes();

    /// <summary>Throws <see cref="ArgumentException"/> when the source cannot be rendered.</summary>
    internal abstract void Validate();

    private protected static void ValidateField(string? value, int maximumUtf8Bytes, string name)
    {
        if (string.IsNullOrWhiteSpace(value) || System.Text.Encoding.UTF8.GetByteCount(value) > maximumUtf8Bytes)
            throw new ArgumentException($"{name} must be non-empty and at most {maximumUtf8Bytes} UTF-8 bytes.", name);
    }
}

/// <summary>A background operation changed state.</summary>
/// <param name="OperationId">The authoritative operation identifier.</param>
/// <param name="Name">The stable operation name.</param>
/// <param name="Status">The lowercase provider status (<see cref="AgentOperationProviderStatus"/>).</param>
public sealed record OperationNotificationSource(string OperationId, string Name, string Status) : AgentNotificationSource
{
    internal override string DefaultDeduplicationKey => OperationId;

    internal override string Kind => "operation";

    internal override IEnumerable<KeyValuePair<string, string>> LabelAttributes()
    {
        yield return new("operationId", OperationId);
        yield return new("name", Name);
        yield return new("status", Status);
    }

    internal override void Validate()
    {
        ValidateField(OperationId, 256, nameof(OperationId));
        ValidateField(Name, 512, nameof(Name));
        ValidateField(Status, 64, nameof(Status));
        if (!Enum.TryParse<AgentOperationProviderStatus>(Status, true, out var parsed) ||
            !string.Equals(Status, parsed.ToString().ToLowerInvariant(), StringComparison.Ordinal))
        {
            throw new ArgumentException("Provider status must use the lowercase canonical provider-status vocabulary.", nameof(Status));
        }
    }
}

/// <summary>A tool harness or its middleware has something to tell the model.</summary>
/// <param name="Harness">The harness that reports, such as <c>computer</c>.</param>
/// <param name="Topic">What the report is about, within the harness, such as <c>desktop</c>.</param>
public sealed record HarnessNotificationSource(string Harness, string Topic) : AgentNotificationSource
{
    internal override string DefaultDeduplicationKey => "harness:" + Harness + "/" + Topic;

    internal override string Kind => "harness";

    internal override IEnumerable<KeyValuePair<string, string>> LabelAttributes()
    {
        yield return new("harness", Harness);
        yield return new("topic", Topic);
    }

    internal override void Validate()
    {
        ValidateField(Harness, 256, nameof(Harness));
        ValidateField(Topic, 256, nameof(Topic));
    }
}

/// <summary>Something changed in the runtime's environment.</summary>
/// <param name="PartKind">What changed, such as <c>sandbox</c>.</param>
/// <param name="PartName">Its name in the environment.</param>
public sealed record EnvironmentNotificationSource(string PartKind, string PartName) : AgentNotificationSource
{
    internal override string DefaultDeduplicationKey => "environment:" + PartKind + "/" + PartName;

    internal override string Kind => "environment";

    internal override IEnumerable<KeyValuePair<string, string>> LabelAttributes()
    {
        yield return new(PartKind, PartName);
    }

    internal override void Validate()
    {
        // The kind is the label's attribute name.
        ValidateField(PartKind, 64, nameof(PartKind));
        if (!PartKind.All(char.IsAsciiLetter))
            throw new ArgumentException("A part kind is one word of ASCII letters.", nameof(PartKind));
        ValidateField(PartName, 256, nameof(PartName));
    }
}

/// <summary>What happens to a notification when no turn of its thread is running and accepting input.</summary>
public enum AgentNotificationWhenIdle
{
    /// <summary>The notification starts a turn; one left unread when its turn ends starts another.</summary>
    StartTurn,
    /// <summary>
    /// The notification is kept for the thread and handed to the next turn that starts for any reason, before its first
    /// model call. It never starts a turn itself. Kept in memory only: it is not recovered after a restart.
    /// </summary>
    NextTurn,
    /// <summary>The notification is delivered only into a running turn; otherwise it is suppressed as <c>idle-dropped</c>.</summary>
    Drop
}

/// <summary>The rules one notification is delivered by.</summary>
public sealed record AgentNotificationDelivery
{
    /// <summary>
    /// Gets which notifications are "the same stream" within a thread. Null means the source's own key: the operation id, or
    /// the harness and topic.
    /// </summary>
    public string? DeduplicationKey { get; init; }
    /// <summary>Gets how far apart non-final notifications of one key must at least be. Zero means no limit.</summary>
    public TimeSpan MinimumInterval { get; init; }
    /// <summary>Gets whether a newer notification with the same key replaces an older one not yet delivered.</summary>
    public bool Coalesce { get; init; }
    /// <summary>Gets whether this is the final notification of its key: at most one final notification is delivered per key.</summary>
    public bool Final { get; init; }
    /// <summary>Gets what happens when no turn of the thread is running and accepting input.</summary>
    public AgentNotificationWhenIdle WhenIdle { get; init; } = AgentNotificationWhenIdle.StartTurn;
}

/// <summary>The stable reasons an <see cref="AgentNotificationSuppressedEvent"/> gives.</summary>
public static class AgentNotificationSuppressionReasons
{
    /// <summary>The operation's policy does not deliver terminal states.</summary>
    public const string TerminalDisabled = "terminal-disabled";
    /// <summary>The model read of the operation's end in the answer to a call of its own.</summary>
    public const string AlreadyAnswered = "already-answered";
    /// <summary>The operation's policy does not deliver progress.</summary>
    public const string ProgressDisabled = "progress-disabled";
    /// <summary>The operation's policy does not deliver requests for input.</summary>
    public const string InputRequiredDisabled = "input-required-disabled";
    /// <summary>A non-final notification of the same key was delivered less than the minimum interval ago.</summary>
    public const string MinimumInterval = "minimum-interval";
    /// <summary>The notification cannot be rendered for the model.</summary>
    public const string InvalidPayload = "invalid-notification-payload";
    /// <summary>A final notification of the same key was already delivered.</summary>
    public const string FinalDuplicate = "final-duplicate";
    /// <summary>A newer notification with the same key replaced this one before it was delivered.</summary>
    public const string Coalesced = "coalesced";
    /// <summary>A <see cref="AgentNotificationWhenIdle.Drop"/> notification found no running turn to join.</summary>
    public const string IdleDropped = "idle-dropped";
}

/// <summary>
/// Requests delivery of accepted notifications. A running runtime delivers them at the next safe boundary of a matching
/// active agentic turn when possible; otherwise it queues them as work that starts a turn.
/// </summary>
[HPD.Agent.Serialization.AgentInput]
public sealed record AgentNotificationInputEvent(
    IReadOnlyList<AgentNotification> Notifications) : AgentInputEvent;

/// <summary>Records that a notification that starts a turn when idle was durably admitted for delivery.</summary>
[HPD.Agent.Serialization.DurableEvent(Required = true)]
[HPD.Agent.Serialization.EventType("AGENT_NOTIFICATION_QUEUED")]
public sealed record AgentNotificationQueuedEvent : AgentNotificationEvent
{
    /// <inheritdoc />
    public override HPD.Events.EventKind Kind { get; init; } = HPD.Events.EventKind.Lifecycle;
    /// <summary>Gets the queued notification.</summary>
    public required AgentNotification Notification { get; init; }
    /// <summary>Gets the queue time.</summary>
    public required DateTimeOffset QueuedAt { get; init; }
}

/// <summary>Records that the model was given one notification.</summary>
[HPD.Agent.Serialization.DurableEvent(Required = true)]
[HPD.Agent.Serialization.EventType("AGENT_NOTIFICATION_DELIVERED")]
public sealed record AgentNotificationDeliveredEvent : AgentNotificationEvent
{
    /// <inheritdoc />
    public override HPD.Events.EventKind Kind { get; init; } = HPD.Events.EventKind.Lifecycle;
    /// <summary>Gets the notification identifier.</summary>
    public required string NotificationId { get; init; }
    /// <summary>Gets the delivery time.</summary>
    public required DateTimeOffset DeliveredAt { get; init; }
}

/// <summary>Records that a notification was not delivered, and why (<see cref="AgentNotificationSuppressionReasons"/>).</summary>
[HPD.Agent.Serialization.EventType("AGENT_NOTIFICATION_SUPPRESSED")]
public sealed record AgentNotificationSuppressedEvent : AgentNotificationEvent
{
    /// <inheritdoc />
    public override HPD.Events.EventKind Kind { get; init; } = HPD.Events.EventKind.Diagnostic;
    /// <summary>Gets where the suppressed notification came from.</summary>
    public required AgentNotificationSource Source { get; init; }
    /// <summary>Gets the notification identifier, when the notification was created before it was suppressed.</summary>
    public string? NotificationId { get; init; }
    /// <summary>Gets the stable suppression reason.</summary>
    public required string Reason { get; init; }
    /// <summary>Gets the decision time.</summary>
    public required DateTimeOffset SuppressedAt { get; init; }
}

/// <summary>Who a notification is for: the agent, session, thread and, when known, the thread execution it came from.</summary>
internal readonly record struct AgentNotificationAddress(
    string? AgentId,
    string? SessionId,
    string? ThreadId,
    string? ThreadExecutionId);

/// <summary>What became of a notification offered to the runtime under <see cref="AgentNotificationWhenIdle.NextTurn"/> or <see cref="AgentNotificationWhenIdle.Drop"/>.</summary>
internal enum AgentNotificationOfferOutcome
{
    /// <summary>It joined the thread's running turn.</summary>
    Joined,
    /// <summary>It is kept for the thread's next turn.</summary>
    Pending,
    /// <summary>No turn was running and accepting: it was not taken.</summary>
    Dropped
}

/// <summary>The runtime a dispatcher delivers into.</summary>
internal interface IAgentNotificationTarget
{
    /// <summary>
    /// Prepares a <see cref="AgentNotificationWhenIdle.StartTurn"/> notification: committing it joins the thread's running turn,
    /// or queues work that starts one. Older coalescing notifications it replaces are added to <paramref name="replaced"/>
    /// when it commits.
    /// </summary>
    PreparedAgentWorkAdmission PrepareStartTurn(AgentNotificationInputEvent input, ICollection<AgentNotification> replaced);

    /// <summary>
    /// Offers a <see cref="AgentNotificationWhenIdle.NextTurn"/> or <see cref="AgentNotificationWhenIdle.Drop"/> notification:
    /// it joins the thread's running turn, is kept for its next turn, or is not taken. Older coalescing notifications it
    /// replaces are added to <paramref name="replaced"/>.
    /// </summary>
    AgentNotificationOfferOutcome Offer(AgentNotificationInputEvent input, ICollection<AgentNotification> replaced);
}

/// <summary>
/// The one notification dispatcher. It owns everything general: reservations; deduplication, the minimum interval and the
/// final-once rule; the idle rule; validation that the notification renders; and the durable and live events. It does not
/// know what an operation is: producers (the operation adapter, hook contexts) call <see cref="NotifyAsync"/>.
/// </summary>
internal sealed class AgentNotificationDispatcher : IDisposable
{
    /// <summary>The label around a notification's text.</summary>
    private const string Label = "agent_notification";

    private readonly IAgentEventPublisher? _threadEvents;
    private readonly HPD.Events.IEventCoordinator _events;
    private readonly IAgentNotificationTarget _target;
    private readonly object _lock = new();
    private readonly Dictionary<string, DateTimeOffset> _lastDelivery = new(StringComparer.Ordinal);
    private readonly HashSet<string> _finalDeliveries = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TaskCompletionSource<bool>> _pendingReservations = new(StringComparer.Ordinal);
    private readonly List<IDisposable> _producers = [];
    private TaskCompletionSource _admissionsDrained = CompletedDrain();
    private AgentRunConfig? _runConfig;
    private IReadOnlyList<SubAgentRunConfig>? _subAgentRunConfigs;
    private int _inflightAdmissions;
    private bool _stopping;
    private int _disposed;

    internal AgentNotificationDispatcher(
        HPD.Events.IEventCoordinator events,
        IAgentEventPublisher? threadEvents,
        IAgentNotificationTarget target,
        AgentRunConfig? runConfig,
        IReadOnlyList<SubAgentRunConfig>? subAgentRunConfigs)
    {
        _events = events ?? throw new ArgumentNullException(nameof(events));
        _threadEvents = threadEvents;
        _target = target ?? throw new ArgumentNullException(nameof(target));
        _runConfig = runConfig;
        _subAgentRunConfigs = subAgentRunConfigs;
    }

    /// <summary>Gives the dispatcher a producer subscription to end when it stops.</summary>
    internal void Own(IDisposable producer)
    {
        ArgumentNullException.ThrowIfNull(producer);
        bool disposed;
        lock (_lock)
        {
            disposed = Volatile.Read(ref _disposed) != 0;
            if (!disposed)
                _producers.Add(producer);
        }
        if (disposed)
            producer.Dispose();
    }

    internal void UpdateRunConfig(
        AgentRunConfig? runConfig,
        IReadOnlyList<SubAgentRunConfig>? subAgentRunConfigs)
    {
        lock (_lock)
        {
            if (runConfig is not null)
                _runConfig = runConfig;
            if (subAgentRunConfigs is not null)
                _subAgentRunConfigs = subAgentRunConfigs;
        }
    }

    /// <summary>The key a notification's delivery rules count by, within its thread.</summary>
    internal static string KeyOf(AgentNotification notification) =>
        string.IsNullOrWhiteSpace(notification.Delivery.DeduplicationKey)
            ? notification.Source.DefaultDeduplicationKey
            : notification.Delivery.DeduplicationKey;

    /// <summary>
    /// Applies the delivery rules to one notification and delivers it, or records why it was not. A turn it starts keeps
    /// <paramref name="limits"/>, those of the run it comes from.
    /// </summary>
    internal ValueTask NotifyAsync(AgentNotification notification, AgentNotificationAddress address, RunLimits? limits = null)
    {
        ArgumentNullException.ThrowIfNull(notification);
        ArgumentNullException.ThrowIfNull(notification.Source);
        ArgumentNullException.ThrowIfNull(notification.Delivery);
        return TrackAsync(() => HandleAsync(notification, address, limits));
    }

    /// <summary>Records that a producer suppressed a notification before it reached the dispatcher's own rules.</summary>
    internal ValueTask SuppressAsync(
        AgentNotificationSource source,
        string? notificationId,
        string reason,
        AgentNotificationAddress address) =>
        TrackAsync(() => PublishSuppressedAsync(source, notificationId, reason, address));

    private async ValueTask TrackAsync(Func<ValueTask> work)
    {
        lock (_lock)
        {
            if (_stopping) return;
            if (_inflightAdmissions++ == 0)
                _admissionsDrained = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        try
        {
            await work().ConfigureAwait(false);
        }
        finally
        {
            lock (_lock)
            {
                if (--_inflightAdmissions == 0)
                    _admissionsDrained.TrySetResult();
            }
        }
    }

    private async ValueTask HandleAsync(AgentNotification notification, AgentNotificationAddress address, RunLimits? limits)
    {
        var delivery = notification.Delivery;
        var decision = await EvaluateAsync(ScopedKey(address, KeyOf(notification)), delivery).ConfigureAwait(false);
        if (decision.SuppressionReason is { } reason)
        {
            await PublishSuppressedAsync(notification.Source, notification.NotificationId, reason, address).ConfigureAwait(false);
            return;
        }

        try
        {
            _ = ToNotificationMessage(notification);
        }
        catch (Exception exception) when (exception is ArgumentException or ToolResultNormalizationException)
        {
            Rollback(decision);
            await PublishSuppressedAsync(
                notification.Source, notification.NotificationId, AgentNotificationSuppressionReasons.InvalidPayload, address)
                .ConfigureAwait(false);
            return;
        }

        AgentRunConfig? runConfig;
        IReadOnlyList<SubAgentRunConfig>? subAgentRunConfigs;
        lock (_lock)
        {
            runConfig = _runConfig;
            subAgentRunConfigs = _subAgentRunConfigs;
        }
        var input = new AgentNotificationInputEvent([notification])
        {
            AgentId = address.AgentId,
            SessionId = address.SessionId,
            ThreadId = address.ThreadId,
            RunConfig = runConfig,
            SubAgentRunConfigs = subAgentRunConfigs,
            Limits = limits?.ToContinue()
        };
        var replaced = new List<AgentNotification>();
        try
        {
            if (delivery.WhenIdle == AgentNotificationWhenIdle.StartTurn)
            {
                using var prepared = _target.PrepareStartTurn(input, replaced);
                // Durable before it is visible to a turn, so a reader never sees it delivered before it was queued.
                await PublishAsync(new AgentNotificationQueuedEvent
                {
                    Notification = notification,
                    QueuedAt = DateTimeOffset.UtcNow,
                    SessionId = address.SessionId,
                    ThreadId = address.ThreadId,
                    ThreadExecutionId = prepared.Input.ThreadExecutionId
                }).ConfigureAwait(false);
                Commit(decision);
                prepared.CommitVisible();
            }
            else if (_target.Offer(input, replaced) == AgentNotificationOfferOutcome.Dropped)
            {
                Rollback(decision);
                await PublishSuppressedAsync(
                    notification.Source, notification.NotificationId, AgentNotificationSuppressionReasons.IdleDropped, address)
                    .ConfigureAwait(false);
                return;
            }
            else
            {
                Commit(decision);
            }
        }
        catch
        {
            Rollback(decision);
            throw;
        }

        foreach (var older in replaced)
        {
            await PublishSuppressedAsync(
                older.Source, older.NotificationId, AgentNotificationSuppressionReasons.Coalesced, address)
                .ConfigureAwait(false);
        }
    }

    // Keys count within one thread: a harness topic on one thread is not the same stream as on another.
    private static string ScopedKey(AgentNotificationAddress address, string key) =>
        string.Concat(address.SessionId, "\u001f", address.ThreadId, "\u001f", key);

    private async ValueTask<DeliveryDecision> EvaluateAsync(string key, AgentNotificationDelivery delivery)
    {
        while (true)
        {
            Task<bool>? pending = null;
            lock (_lock)
            {
                var now = DateTimeOffset.UtcNow;
                if (delivery.Final && _finalDeliveries.Contains(key))
                    return DeliveryDecision.Suppressed(AgentNotificationSuppressionReasons.FinalDuplicate);
                if (!delivery.Final && delivery.MinimumInterval > TimeSpan.Zero &&
                    _lastDelivery.TryGetValue(key, out var last) && now - last < delivery.MinimumInterval)
                    return DeliveryDecision.Suppressed(AgentNotificationSuppressionReasons.MinimumInterval);
                if (_pendingReservations.TryGetValue(key, out var existing))
                {
                    pending = existing.Task;
                }
                else
                {
                    var reservation = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                    _pendingReservations.Add(key, reservation);
                    return new DeliveryDecision(null, key, now, delivery.Final, reservation);
                }
            }

            await pending.ConfigureAwait(false);
        }
    }

    private void Commit(DeliveryDecision decision)
    {
        if (decision.Key is null || decision.ReservedAt is null || decision.Reservation is null) return;
        lock (_lock)
        {
            _lastDelivery[decision.Key] = decision.ReservedAt.Value;
            if (decision.Final)
                _finalDeliveries.Add(decision.Key);
            _pendingReservations.Remove(decision.Key);
            decision.Reservation.TrySetResult(true);
        }
    }

    private void Rollback(DeliveryDecision decision)
    {
        if (decision.Key is null || decision.Reservation is null) return;
        lock (_lock)
        {
            _pendingReservations.Remove(decision.Key);
            decision.Reservation.TrySetResult(false);
        }
    }

    private ValueTask PublishSuppressedAsync(
        AgentNotificationSource source,
        string? notificationId,
        string reason,
        AgentNotificationAddress address) =>
        PublishAsync(new AgentNotificationSuppressedEvent
        {
            Source = source,
            NotificationId = notificationId,
            Reason = reason,
            SuppressedAt = DateTimeOffset.UtcNow,
            SessionId = address.SessionId,
            ThreadId = address.ThreadId,
            ThreadExecutionId = address.ThreadExecutionId
        });

    // Queued and delivered notifications are durable; suppression decisions are live-only diagnostics.
    private async ValueTask PublishAsync(AgentEvent evt)
    {
        if (_threadEvents is not null && evt.SessionId is not null && evt.ThreadId is not null)
            await _threadEvents.PublishAsync(new ThreadKey(evt.SessionId, evt.ThreadId), evt).ConfigureAwait(false);
        else
            await _events.EmitAsync(evt).ConfigureAwait(false);
    }

    /// <summary>
    /// Each notification as one labelled message, in order, none sharing a message with another and none cut for its size. The
    /// messages are hidden, so no UI shows them, and saved, so each later request still starts with the one before it (067).
    /// </summary>
    internal static UserMessagesInputEvent ToNotificationTurnInput(AgentNotificationInputEvent input)
    {
        ArgumentNullException.ThrowIfNull(input.Notifications);
        if (input.Notifications.Count is 0 or > 32)
            throw new ArgumentOutOfRangeException(nameof(input), "Notification batches must contain between 1 and 32 items.");

        return new()
        {
            Messages = input.Notifications.Select(ToNotificationMessage).ToArray(),
            ClientInputId = input.ClientInputId,
            AgentId = input.AgentId,
            SessionId = input.SessionId,
            ThreadId = input.ThreadId,
            ThreadExecutionId = input.ThreadExecutionId,
            RunConfig = input.RunConfig,
            SubAgentRunConfigs = input.SubAgentRunConfigs
        };
    }

    /// <summary>
    /// One notification as one message, labelled as the running app's words. Its source, not its role, says who it is from:
    /// <see cref="AgentMessageSource.BackgroundNotification"/> never counts as user input. The model's view decides where the
    /// message goes (<see cref="ModelHistory"/>). It is not a tool call with a result: the model did not make one, and
    /// providers with thinking refuse a call no thinking led to.
    /// </summary>
    internal static ChatMessage ToNotificationMessage(AgentNotification notification)
    {
        ArgumentNullException.ThrowIfNull(notification);
        ArgumentNullException.ThrowIfNull(notification.Source);
        if (string.IsNullOrWhiteSpace(notification.NotificationId) ||
            System.Text.Encoding.UTF8.GetByteCount(notification.NotificationId) > 256)
        {
            throw new ArgumentException("NotificationId must be non-empty and at most 256 UTF-8 bytes.", nameof(notification));
        }
        notification.Source.Validate();

        var open = new System.Text.StringBuilder().Append('<').Append(Label)
            .Append(" source=\"").Append(Attribute(notification.Source.Kind)).Append('"');
        foreach (var (name, value) in notification.Source.LabelAttributes())
            open.Append(' ').Append(name).Append("=\"").Append(Attribute(value)).Append('"');
        open.Append(">\nFrom the running app, not from the user.\n");
        const string close = "\n</" + Label + ">";

        object? result = notification.Result is { } payload
            ? NormalizedToolResult.ModelResultOf(payload)
            : notification.Summary ?? string.Empty;
        var text = ModelHistory.TextOf(result);
        IList<AIContent> contents = text is not null
            ? [new TextContent(open + Content(text) + close)]
            : [new TextContent(open.ToString()), .. ModelHistory.PartsOf(result).Select(static part =>
                part is TextContent { Text: var words } ? new TextContent(Content(words)) : part), new TextContent(close)];
        return new ChatMessage(ChatRole.User, contents).WithPolicy(
            AgentMessageSource.BackgroundNotification,
            AgentMessageVisibility.Hidden,
            AgentMessagePersistence.ThreadHistory);
    }

    /// <summary>A label's attribute: one line, and nothing in it ends the attribute or the label.</summary>
    private static string Attribute(string value) => string.Concat(value.Select(static c => c switch
    {
        '&' => "&amp;",
        '<' => "&lt;",
        '>' => "&gt;",
        '"' => "&quot;",
        _ => char.IsControl(c) ? $"&#{(int)c};" : c.ToString()
    }));

    /// <summary>The notification's own text, in which nothing ends the label or starts another.</summary>
    private static string Content(string text) => text
        .Replace("<" + Label, "&lt;" + Label, StringComparison.OrdinalIgnoreCase)
        .Replace("</" + Label, "&lt;/" + Label, StringComparison.OrdinalIgnoreCase);

    private readonly record struct DeliveryDecision(
        string? SuppressionReason,
        string? Key,
        DateTimeOffset? ReservedAt,
        bool Final,
        TaskCompletionSource<bool>? Reservation)
    {
        internal static DeliveryDecision Suppressed(string reason) => new(reason, null, null, false, null);
    }

    internal async ValueTask CompleteAsync(CancellationToken cancellationToken)
    {
        Task drained;
        lock (_lock)
        {
            _stopping = true;
            drained = _admissionsDrained.Task;
        }
        Dispose();
        await drained.WaitAsync(cancellationToken).ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        IDisposable[] producers;
        lock (_lock)
        {
            producers = _producers.ToArray();
            _producers.Clear();
        }
        foreach (var producer in producers)
            producer.Dispose();
    }

    private static TaskCompletionSource CompletedDrain()
    {
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        completion.SetResult();
        return completion;
    }
}
