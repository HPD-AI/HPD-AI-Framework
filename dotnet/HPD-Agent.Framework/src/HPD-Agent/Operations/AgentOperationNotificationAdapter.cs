namespace HPD.Agent;

/// <summary>
/// The operation source of notifications. It subscribes to operation state changes, applies the operation-only inclusion
/// rules of <see cref="AgentOperationNotificationPolicy"/> and maps each change it keeps to an <see cref="AgentNotification"/>:
/// an <see cref="OperationNotificationSource"/>, final for terminal states, the policy's deduplication key and interval, and
/// <see cref="AgentNotificationWhenIdle.StartTurn"/>. Everything else is the dispatcher's.
/// </summary>
internal sealed class AgentOperationNotificationAdapter : IDisposable
{
    private readonly AgentNotificationDispatcher _dispatcher;
    private readonly IDisposable _subscription;

    private AgentOperationNotificationAdapter(HPD.Events.IEventCoordinator events, AgentNotificationDispatcher dispatcher)
    {
        _dispatcher = dispatcher;
        _subscription = events.Subscribe<AgentOperationTransitionedEvent>(HandleAsync);
    }

    /// <summary>Subscribes the adapter to <paramref name="events"/>; it stops when <paramref name="dispatcher"/> stops.</summary>
    internal static AgentOperationNotificationAdapter Attach(
        HPD.Events.IEventCoordinator events,
        AgentNotificationDispatcher dispatcher)
    {
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(dispatcher);
        var adapter = new AgentOperationNotificationAdapter(events, dispatcher);
        dispatcher.Own(adapter);
        return adapter;
    }

    private ValueTask HandleAsync(AgentOperationTransitionedEvent evt)
    {
        var operation = evt.Operation;
        var policy = operation.Notification;
        var terminal = operation.ProviderStatus is AgentOperationProviderStatus.Completed or
            AgentOperationProviderStatus.Failed or AgentOperationProviderStatus.Cancelled;
        var inputRequired = operation.ProviderStatus == AgentOperationProviderStatus.InputRequired;
        var source = new OperationNotificationSource(
            operation.OperationId,
            operation.Name,
            operation.ProviderStatus.ToString().ToLowerInvariant());
        var address = new AgentNotificationAddress(
            operation.Address.AgentId, evt.SessionId, evt.ThreadId, evt.ThreadExecutionId);

        var excluded = terminal && !policy.IncludeTerminal ? AgentNotificationSuppressionReasons.TerminalDisabled
            : terminal && operation.Completion is { AlreadyAnswered: true } ? AgentNotificationSuppressionReasons.AlreadyAnswered
            : inputRequired && !policy.IncludeInputRequired ? AgentNotificationSuppressionReasons.InputRequiredDisabled
            : !terminal && !inputRequired && !policy.IncludeProgress ? AgentNotificationSuppressionReasons.ProgressDisabled
            : null;
        if (excluded is not null)
            return _dispatcher.SuppressAsync(source, null, excluded, address);

        return _dispatcher.NotifyAsync(new AgentNotification
        {
            NotificationId = Guid.NewGuid().ToString("N"),
            Source = source,
            Summary = OperationSummary.Bound(operation.Completion?.Summary ?? operation.Failure?.Message),
            Result = ResultOf(operation),
            Delivery = new AgentNotificationDelivery
            {
                DeduplicationKey = string.IsNullOrWhiteSpace(policy.DeduplicationKey)
                    ? operation.OperationId
                    : policy.DeduplicationKey,
                // The interval paces routine progress; a request for input is never held back by it.
                MinimumInterval = inputRequired ? TimeSpan.Zero : policy.MinimumInterval,
                Final = terminal,
                WhenIdle = AgentNotificationWhenIdle.StartTurn
            }
        }, address, operation.Limits);
    }

    // What the model is given: the operation's full result; for a source that reports only text (a summary, a failure message)
    // that whole text. Never the bounded summary.
    private static ToolResultPayload? ResultOf(AgentOperationSnapshot operation) =>
        operation.Completion?.ResultPayload
        ?? (operation.Completion?.Summary is { } summary ? new ToolResultPayload(Text: summary) : null)
        ?? (operation.Failure?.Message is { } message ? new ToolResultPayload(Text: message) : null);

    public void Dispose() => _subscription.Dispose();
}

/// <summary>The one cut of a result's short summary (for UIs and events; never the model's copy).</summary>
internal static class OperationSummary
{
    internal const int MaximumLength = 4096;

    /// <summary>Cuts <paramref name="value"/> to at most 4096 characters, never between the two halves of a surrogate pair.</summary>
    internal static string? Bound(string? value)
    {
        if (value is null || value.Length <= MaximumLength)
            return value;
        var end = MaximumLength;
        if (char.IsHighSurrogate(value[end - 1]) && char.IsLowSurrogate(value[end]))
            end--;
        return value[..end];
    }
}
