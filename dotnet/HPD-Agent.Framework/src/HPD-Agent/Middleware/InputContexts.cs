using HPD.Agent.Serialization;

namespace HPD.Agent.Middleware;

public sealed class BeforeInputContext
{
    internal BeforeInputContext(
        AgentInputEvent input,
        AgentInputHandlingContext handling)
    {
        Input = input ?? throw new ArgumentNullException(nameof(input));
        Handling = handling ?? throw new ArgumentNullException(nameof(handling));
        _threadExecutionId = handling.ActiveInput?.ThreadExecutionId ?? input.ThreadExecutionId;
    }

    // Taken from the input as admitted, before a hook can replace it.
    private readonly string? _threadExecutionId;

    public AgentInputEvent Input { get; private set; }
    internal AgentInputHandlingContext Handling { get; }
    public bool Cancelled { get; private set; }
    public string? CancelReason { get; private set; }

    public string AgentName => Handling.AgentName;
    public string AgentId => Handling.AgentId;
    public AgentConfig AgentConfig => Handling.Config;
    public ISessionStore? SessionStore => Handling.RuntimeOptions.SessionStore;
    public IAgentStore? AgentStore => Handling.RuntimeOptions.AgentStore;
    public AgentEventComposition? EventComposition => Handling.RuntimeOptions.EventComposition;
    public IServiceProvider? Services => Handling.Services;

    /// <summary>
    /// The channel the input's run answers: its key, scope, sender and capabilities. Null when no channel sent it.
    /// </summary>
    public Channels.IChannelContext? Channel =>
        Channels.RunChannelContext.Of(Handling.RuntimeOptions, Handling.EventCoordinator, _threadExecutionId, Handling.SaidOutput);

    public void ReplaceInput(AgentInputEvent input)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (Cancelled)
            throw new InvalidOperationException("Cannot replace an input after it has been cancelled.");

        // Without its ID the message could be written twice: a hook that builds a new one need not think of it.
        if (input is AppendUserMessageInputEvent { Message: { MessageId: null or "" } message } append &&
            Input is AppendUserMessageInputEvent { Message.MessageId: { Length: > 0 } messageId })
        {
            message = message.Clone();
            message.MessageId = messageId;
            input = append with { Message = message };
        }

        Input = input;
    }

    public void CancelInput(string? reason = null)
    {
        Cancelled = true;
        CancelReason = reason;
    }

    /// <summary>
    /// Adds <paramref name="text"/> as an assistant message to this input's execution, without a model call. It is
    /// committed before any model reply that follows, and still committed when the input is cancelled. Returns when
    /// staged. Only work input has an execution; for a control input this throws.
    /// </summary>
    /// <exception cref="InvalidOperationException">The input runs no execution.</exception>
    public ValueTask SayAsync(string text, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Handling.SaidOutput.Stage(text);
        return ValueTask.CompletedTask;
    }
}

public sealed class AfterInputContext
{
    internal AfterInputContext(
        AgentInputEvent input,
        AgentInputHandlingContext handling,
        AgentTurnResult result,
        Exception? error,
        bool cancelled,
        TimeSpan duration,
        AgentInputCancellation? cancellation = null)
    {
        Input = input ?? throw new ArgumentNullException(nameof(input));
        Handling = handling ?? throw new ArgumentNullException(nameof(handling));
        Result = result ?? throw new ArgumentNullException(nameof(result));
        Error = error;
        Cancelled = cancelled;
        Duration = duration;
        Cancellation = cancelled ? cancellation ?? handling.ActiveInput?.CancellationInfo : null;
        _threadExecutionId = handling.ActiveInput?.ThreadExecutionId ?? input.ThreadExecutionId;
    }

    private readonly string? _threadExecutionId;

    public AgentInputEvent Input { get; }
    internal AgentInputHandlingContext Handling { get; }
    public AgentTurnResult Result { get; }
    public Exception? Error { get; }
    public bool Cancelled { get; }
    public TimeSpan Duration { get; }
    public AgentInputCancellation? Cancellation { get; }

    /// <summary>
    /// Adds <paramref name="text"/> as an assistant message to this input's execution, without a model call. It is
    /// committed when the hook returns, unless the execution failed. Returns when staged.
    /// </summary>
    /// <exception cref="InvalidOperationException">The input runs no execution.</exception>
    public ValueTask SayAsync(string text, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Handling.SaidOutput.Stage(text);
        return ValueTask.CompletedTask;
    }

    public string AgentName => Handling.AgentName;
    public string AgentId => Handling.AgentId;
    public AgentConfig AgentConfig => Handling.Config;
    public ISessionStore? SessionStore => Handling.RuntimeOptions.SessionStore;
    public IAgentStore? AgentStore => Handling.RuntimeOptions.AgentStore;
    public AgentEventComposition? EventComposition => Handling.RuntimeOptions.EventComposition;
    public IServiceProvider? Services => Handling.Services;

    /// <summary>
    /// The channel the input's run answers: its key, scope, sender and capabilities. Null when no channel sent it.
    /// </summary>
    public Channels.IChannelContext? Channel =>
        Channels.RunChannelContext.Of(Handling.RuntimeOptions, Handling.EventCoordinator, _threadExecutionId, Handling.SaidOutput);
}
