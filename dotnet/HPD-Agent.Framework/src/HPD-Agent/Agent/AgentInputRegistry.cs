using System.Collections.Immutable;

namespace HPD.Agent;

/// <summary>
/// Handles one input type a package adds to a runtime with
/// <see cref="AgentRuntimeFeatureContext.AddInput{TInput}"/>.
/// </summary>
/// <typeparam name="TInput">The input type.</typeparam>
public interface IAgentInputHandler<in TInput>
    where TInput : AgentInputEvent
{
    /// <summary>Handles <paramref name="input"/> on the agent that runs it.</summary>
    ValueTask<AgentInputResult> HandleAsync(
        TInput input,
        AgentInputContext context,
        CancellationToken cancellationToken);
}

/// <summary>What the agent that runs a package's input gives its handler.</summary>
public sealed class AgentInputContext
{
    private readonly AgentInputEvent _input;
    private readonly AgentInputRoutingClass _routingClass;
    private readonly AgentInputHandlingContext _context;

    internal AgentInputContext(
        AgentInputEvent input,
        AgentInputRoutingClass routingClass,
        AgentInputHandlingContext context)
    {
        _input = input;
        _routingClass = routingClass;
        _context = context;
    }

    /// <summary>The id of the agent that runs the input.</summary>
    public string AgentId => _context.AgentId;

    /// <summary>The name of the agent that runs the input.</summary>
    public string AgentName => _context.AgentName;

    /// <summary>The runtime's services.</summary>
    public IServiceProvider? Services => _context.Services;

    /// <summary>The input's run configuration, or the runtime's when the input has none.</summary>
    public AgentRunConfig? RunConfig => _input.RunConfig ?? _context.RuntimeRunConfig;

    /// <summary>
    /// The labels of the input's run (<see cref="AgentRunOptions.Labels"/>), which its events carry, such as a
    /// channel's <see cref="Channels.ChannelLabels"/>; null when it has none.
    /// </summary>
    public IReadOnlyDictionary<string, string>? Labels => _input.Scope?.Labels;

    /// <summary>
    /// Runs <paramref name="messages"/> as a turn of this input's execution, on the input's session and thread, with
    /// the input's run configuration. Only a work input runs a turn.
    /// </summary>
    /// <exception cref="InvalidOperationException">The input is not work.</exception>
    public Task<AgentTurnResult> RunMessagesAsync(
        IReadOnlyList<Microsoft.Extensions.AI.ChatMessage> messages,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        if (_routingClass != AgentInputRoutingClass.Work)
            throw new InvalidOperationException("Only a work input runs a turn.");
        return _context.RunMessagesAsync(
            _input,
            TurnMessagesInput.For(_input, messages),
            _context.ActiveInput,
            _context.EventCoordinator,
            cancellationToken);
    }

    /// <summary>
    /// Writes <paramref name="messages"/> to the input's thread as part of this input's execution, without a model
    /// call: a user message as what the execution answers, an assistant message as its reply. Observers get ordinary
    /// message events of the execution, carrying its labels; a user message also carries the input's
    /// <see cref="AgentInputEvent.ClientInputId"/>. The model sees the messages in history on the next turn. Text said
    /// earlier in the execution is written first. Returns when the messages are committed.
    /// </summary>
    /// <remarks>
    /// Return the user messages from the input type's <see cref="AgentInputEvent.UserMessages"/> too, so admission
    /// refuses a message ID the thread already holds and the execution's start names their author. Each message gets
    /// a <c>MessageId</c> when it has none.
    /// </remarks>
    /// <param name="messages">User and assistant messages, in the order they are written.</param>
    /// <param name="cancellationToken">Cancels writing.</param>
    /// <exception cref="InvalidOperationException">The input is not work.</exception>
    /// <exception cref="ArgumentException">A message is neither a user nor an assistant message.</exception>
    public async ValueTask CommitMessagesAsync(
        IReadOnlyList<Microsoft.Extensions.AI.ChatMessage> messages,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messages);
        if (_routingClass != AgentInputRoutingClass.Work)
            throw new InvalidOperationException("Only a work input writes messages to its thread.");
        foreach (var message in messages)
        {
            ArgumentNullException.ThrowIfNull(message, nameof(messages));
            if (message.Role != Microsoft.Extensions.AI.ChatRole.User &&
                message.Role != Microsoft.Extensions.AI.ChatRole.Assistant)
                throw new ArgumentException(
                    $"An input writes user and assistant messages to its thread, not '{message.Role}' messages.",
                    nameof(messages));
        }
        if (messages.Count == 0)
            return;
        await AgentInputDispatcher.CommitSaidAsync(_input, _context, cancellationToken).ConfigureAwait(false);
        await _context.CommitSaidAsync(_input, messages, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>
/// The input types one runtime handles: the built-in ones, then those its features add. Every agent the runtime
/// builds reads it, so an input a feature adds reaches agents that were already built.
/// </summary>
internal sealed class AgentInputRegistry
{
    private ImmutableDictionary<Type, AgentInputHandlerRegistration> _registrations;

    private AgentInputRegistry(ImmutableDictionary<Type, AgentInputHandlerRegistration> registrations) =>
        _registrations = registrations;

    internal static AgentInputRegistry CreateBuiltIn() =>
        new(AgentInputDispatcher.CreateBuiltInHandlers().ToImmutableDictionary(static registration => registration.InputType));

    internal bool TryGet(Type inputType, out AgentInputHandlerRegistration registration) =>
        _registrations.TryGetValue(inputType, out registration!);

    internal AgentInputHandlerRegistration Get(Type inputType) =>
        TryGet(inputType, out var registration)
            ? registration
            : throw new NotSupportedException($"Event type {inputType.Name} cannot be used as agent input.");

    internal void Add<TInput>(AgentInputRoutingClass routingClass, IAgentInputHandler<TInput> handler)
        where TInput : AgentInputEvent
    {
        ArgumentNullException.ThrowIfNull(handler);
        if (routingClass is not (AgentInputRoutingClass.Work or AgentInputRoutingClass.ActiveControl))
            throw new ArgumentOutOfRangeException(nameof(routingClass), routingClass,
                "A package's input is work or controls the active execution.");
        var registration = new AgentInputHandlerRegistration(
            typeof(TInput), routingClass, new PackageInputHandlerAdapter<TInput>(handler, routingClass));
        if (!ImmutableInterlocked.TryAdd(ref _registrations, typeof(TInput), registration))
            throw new InvalidOperationException($"The runtime already handles '{typeof(TInput).Name}'.");
    }

    private sealed class PackageInputHandlerAdapter<TInput>(
        IAgentInputHandler<TInput> handler,
        AgentInputRoutingClass routingClass) : IRegisteredInputHandler
        where TInput : AgentInputEvent
    {
        public Type InputType => typeof(TInput);

        public ValueTask<AgentInputResult> HandleAsync(
            AgentInputEvent input,
            AgentInputHandlingContext context,
            CancellationToken cancellationToken) =>
            input is TInput typed
                ? handler.HandleAsync(typed, new AgentInputContext(input, routingClass, context), cancellationToken)
                : throw new ArgumentException(
                    $"Input handler for '{typeof(TInput).Name}' cannot handle '{input.GetType().Name}'.", nameof(input));
    }
}

/// <summary>The user-message input that runs a turn for another input, on its scope and execution.</summary>
internal static class TurnMessagesInput
{
    internal static UserMessagesInputEvent For(
        AgentInputEvent input,
        IReadOnlyList<Microsoft.Extensions.AI.ChatMessage> messages) => new()
    {
        Messages = messages, SessionId = input.SessionId, ThreadId = input.ThreadId, AgentId = input.AgentId,
        ClientInputId = input.ClientInputId, ThreadExecutionId = input.ThreadExecutionId,
        RunConfig = input.RunConfig, SubAgentRunConfigs = input.SubAgentRunConfigs
    };
}
