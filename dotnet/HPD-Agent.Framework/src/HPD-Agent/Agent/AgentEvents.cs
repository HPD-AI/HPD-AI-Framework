using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using HPD.Agent.Middleware;
using HPD.Agent.Planning;
using HPD.Agent.Permissions;
using HPD.Agent.Providers;
using HPD.Agent.Serialization;
using Microsoft.Extensions.AI;
using EventChannel = HPD.Events.EventChannel;
using EventDirection = HPD.Events.EventDirection;

namespace HPD.Agent;

/// <summary>
/// Provides hierarchical metadata about which agent emitted an event.
/// Enables event attribution and filtering in multi-agent systems.
/// </summary>
public record AgentMetadata
{
    /// <summary>
    /// The immediate agent that emitted this event (e.g., "WeatherExpert")
    /// </summary>
    public required string AgentName { get; init; }

    /// <summary>
    /// Stable id of the agent that emitted this event. Hierarchy is carried by
    /// <see cref="ParentAgentId"/> and <see cref="AgentChain"/>, not by this id.
    /// </summary>
    public required string AgentId { get; init; }

    /// <summary>
    /// Parent agent ID (null if this is root orchestrator)
    /// </summary>
    public string? ParentAgentId { get; init; }

    /// <summary>
    /// Full agent chain from root to current.
    /// Example: ["Orchestrator", "DomainExpert", "WeatherExpert"]
    /// </summary>
    public IReadOnlyList<string> AgentChain { get; init; } = Array.Empty<string>();

    /// <summary>
    /// Depth in the agent hierarchy (0 = root, 1 = direct SubAgent, etc.)
    /// </summary>
    public int Depth { get; init; }

    /// <summary>
    /// Is this event from a SubAgent (vs root orchestrator)?
    /// </summary>
    [JsonIgnore]
    public bool IsSubAgent => Depth > 0;
}




#region Channel and Direction Enums
// EventChannel and EventDirection enums live in HPD.Events.
#endregion

#region Interruption Types

/// <summary>
/// Source of an interruption request.
/// </summary>
public enum InterruptionSource
{
    /// <summary>User-initiated (clicked stop, pressed Ctrl+C, etc.)</summary>
    User,

    /// <summary>System-initiated (timeout, circuit breaker, error threshold)</summary>
    System,

    /// <summary>Parent agent aborting child agent</summary>
    Parent,

    /// <summary>Middleware-initiated (permission denied, validation failed)</summary>
    Middleware
}

/// <summary>
/// Emitted after an interruption request has been applied to active streams or turns.
/// </summary>
[HPD.Agent.Serialization.DurableEvent(Required = true)]
[HPD.Agent.Serialization.EventType("INTERRUPTION_HANDLED")]
public sealed record InterruptionHandledEvent : AgentEvent
{
    public InterruptionHandledEvent(
        string? eventFlowId,
        string reason,
        InterruptionSource source)
    {
        EventFlowId = eventFlowId;
        Reason = reason;
        Source = source;
        CanInterrupt = false;
    }

    public string Reason { get; init; }
    public InterruptionSource Source { get; init; }

    public override EventChannel Channel { get; init; } = EventChannel.Control;
    public override HPD.Events.EventKind Kind { get; init; } = HPD.Events.EventKind.Control;
}

#endregion

/// <summary>
/// Protocol-agnostic internal events emitted by the agent core.
/// These events represent what actually happened during agent execution,
/// independent of any specific protocol.
///
/// KEY CONCEPTS:
/// - MESSAGE TURN: The entire user interaction (user sends message → agent responds)
///   May contain multiple agent turns if tools are called
/// - AGENT TURN: A single call to the LLM (one iteration in the agentic loop)
///   Multiple agent turns happen within one message turn when using tools
///
/// Inherits from HPD.Events.Event to participate in unified cross-domain event streaming.
/// Adapters convert these to protocol-specific formats as needed.
/// </summary>
public abstract record AgentEvent : HPD.Events.Event
{
    /// <summary>Initializes an event with the supplied creation timestamp.</summary>
    protected AgentEvent(DateTimeOffset timestamp)
        : base(timestamp)
    {
    }

    /// <summary>Initializes an event with the current UTC timestamp.</summary>
    protected AgentEvent()
    {
    }

    /// <summary>
    /// Stable identity assigned when the event is created. Canonical commit preserves it.
    /// </summary>
    public string EventId { get; init; } = Guid.NewGuid().ToString("N");

    /// <summary>
    /// Authoritative position in a committed thread journal. Zero means the event is staged or
    /// has not yet been committed. Runs without a configured session store use the agent-owned
    /// ephemeral journal, so accounted terminal events still receive a canonical position.
    /// </summary>
    public long ThreadSequenceNumber { get; init; }

    /// <summary>
    /// Durable session scope when this event is persisted or replayed from a thread.
    /// </summary>
    public string? SessionId { get; init; }

    /// <summary>
    /// Durable thread scope when this event is persisted or replayed from a thread.
    /// </summary>
    public string? ThreadId { get; init; }

    /// <summary>
    /// Durable identity of the accepted thread execution that produced or owns this event.
    /// Null for structural, administrative, or otherwise execution-independent events.
    /// </summary>
    public virtual string? ThreadExecutionId { get; init; }

    /// <summary>
    /// Canonical attribution for the agent that emitted this event.
    /// When present, this metadata is persisted so live observation and replay remain identical.
    /// </summary>
    public AgentMetadata? Metadata { get; init; }

    /// <summary>
    /// Labels of the run that produced the event, from <see cref="AgentRunOptions.Labels"/>. Persisted with the
    /// event.
    /// </summary>
    public IReadOnlyDictionary<string, string>? Labels { get; init; }

    /// <summary>
    /// OpenTelemetry-compatible trace ID (128-bit, 32 hex chars).
    /// Shared across all events in a single message turn execution.
    /// Set by the agent core at turn start and propagated to all subsequent events.
    /// </summary>
    public string? TraceId { get; init; }

    /// <summary>
    /// OpenTelemetry-compatible span ID (64-bit, 16 hex chars) for this event.
    /// Allows observers to build a parent-child span tree from the event stream.
    /// </summary>
    public string? SpanId { get; init; }

    /// <summary>
    /// Span ID of the parent span, linking this event into the trace hierarchy.
    /// Null for root-level events (MessageTurnStartedEvent).
    /// </summary>
    public string? ParentSpanId { get; init; }

}

/// <summary>
/// Base type for first-class user input events.
/// </summary>
public abstract record AgentInputEvent
{
    internal AgentWorkIdentityAuthority WorkIdentityAuthority { get; init; }
    internal object? WorkIdentityReservation { get; init; }
    internal bool WorkIdentityValidated { get; init; }
    internal AgentRunAdmissionSignal? Admission { get; init; }
    internal AgentBusyBehavior? WhenBusy { get; init; }
    internal ThreadInterruption? Interruption { get; init; }
    internal AgentRunScope? Scope { get; init; }
    /// <summary>The limits of the run that caused this input. They become part of <see cref="RunConfig"/> when the input is captured.</summary>
    internal RunLimits? Limits { get; init; }
    internal ChatResponseFormat? ResponseFormat { get; init; }
    /// <summary>
    /// Client-owned identifier for one input. It reconciles submitted input with admitted transcript messages, and
    /// makes a retry safe: work that repeats a <c>ClientInputId</c> the session already received is admitted as
    /// <see cref="AgentAdmission.Duplicate"/>, and a repeated <see cref="CancelInputEvent"/> answers with the first
    /// cancel's disposition. The session store keeps them for <see cref="SessionStoreOptions.InputReceipts"/>.
    /// </summary>
    public string? ClientInputId { get; init; }

    /// <summary>Session scope for the input event.</summary>
    public string? SessionId { get; init; }

    /// <summary>Thread scope for the input event. Defaults to the agent's thread resolution behavior when null.</summary>
    public string? ThreadId { get; init; }

    /// <summary>Optional target agent identifier for hosted or multi-agent runtimes.</summary>
    public string? AgentId { get; init; }

    /// <summary>Per-run configuration carried with the input event.</summary>
    public AgentRunConfig? RunConfig { get; init; }

    /// <summary>
    /// Per-run shared and exact target configuration for direct subagents invoked while processing this input.
    /// </summary>
    public IReadOnlyList<SubAgentRunConfig>? SubAgentRunConfigs { get; init; }

    /// <summary>Identifier of the accepted input execution assigned by the coordinating runtime.</summary>
    public string? ThreadExecutionId { get; init; }

    /// <summary>
    /// The user messages this input adds to its thread; none by default. Admission refuses one whose caller-set
    /// <c>MessageId</c> the thread already holds with <see cref="ThreadMessageExistsException"/>, after a repeated
    /// <see cref="ClientInputId"/> is admitted as a duplicate, and the execution's
    /// <see cref="ThreadExecutionStartedEvent.Inputs"/> names their author. An input type a package adds that writes
    /// user messages with <see cref="AgentInputContext.CommitMessagesAsync"/> returns them here.
    /// </summary>
    protected internal virtual IReadOnlyList<ChatMessage> UserMessages => [];
}

internal enum AgentWorkIdentityAuthority
{
    FrameworkAllocate,
    CoordinatorAssigned
}

internal sealed record CoordinatorWorkReservation(
    string AgentId,
    string SessionId,
    string ThreadId,
    string ThreadExecutionId)
{
    private Func<CancellationToken, ValueTask>? _promote;
    private Func<ThreadExecutionOutcome, Exception?, CancellationToken, ValueTask>? _finish;

    internal void BindPromotion(
        Func<CancellationToken, ValueTask> promote,
        Func<ThreadExecutionOutcome, Exception?, CancellationToken, ValueTask> finish)
    {
        ArgumentNullException.ThrowIfNull(promote);
        ArgumentNullException.ThrowIfNull(finish);
        if (Interlocked.CompareExchange(ref _promote, promote, null) is not null)
            throw new InvalidOperationException("Coordinator work reservation is already bound.");
        _finish = finish;
    }

    internal ValueTask PromoteAsync(CancellationToken cancellationToken) =>
        (_promote ?? throw new InvalidOperationException("Coordinator work reservation is not bound."))(cancellationToken);

    internal ValueTask FinishAsync(
        ThreadExecutionOutcome outcome,
        Exception? error,
        CancellationToken cancellationToken) =>
        (_finish ?? throw new InvalidOperationException("Coordinator work reservation is not bound."))(
            outcome, error, cancellationToken);

    internal bool Matches(AgentInputEvent input) =>
        string.Equals(AgentId, input.AgentId, StringComparison.Ordinal) &&
        string.Equals(SessionId, input.SessionId, StringComparison.Ordinal) &&
        string.Equals(ThreadId, input.ThreadId, StringComparison.Ordinal) &&
        string.Equals(ThreadExecutionId, input.ThreadExecutionId, StringComparison.Ordinal);
}

/// <summary>
/// Emitted after a coordinating runtime durably accepts an input execution for a thread.
/// </summary>
[HPD.Agent.Serialization.DurableEvent(Required = true)]
[HPD.Agent.Serialization.EventType("THREAD_EXECUTION_STARTED")]
public sealed record ThreadExecutionStartedEvent : AgentThreadEvent
{
    /// <summary>Creates a validated execution-start fact.</summary>
    public ThreadExecutionStartedEvent(
        string threadExecutionId,
        string agentId,
        DateTimeOffset startedAt)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(threadExecutionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        ThreadExecutionId = threadExecutionId;
        AgentId = agentId;
        StartedAt = startedAt;
    }

    /// <summary>Gets the durable identity of the accepted thread execution.</summary>
    [AllowNull]
    public override string ThreadExecutionId { get; init; }

    /// <summary>Gets the agent that owns the accepted execution.</summary>
    public string AgentId { get; init; }

    /// <summary>Gets when the runtime accepted the execution.</summary>
    public DateTimeOffset StartedAt { get; init; }

    /// <summary>
    /// Gets the inputs the execution's turn answers, one per input in the order they were sent, with who sent each.
    /// </summary>
    public IReadOnlyList<AgentTurnInput> Inputs { get; init; } = [];

    public override HPD.Events.EventKind Kind { get; init; } = HPD.Events.EventKind.Lifecycle;
    public override EventChannel Channel { get; init; } = EventChannel.Control;
}

/// <summary>An input a turn answers, and who sent it.</summary>
/// <param name="ClientInputId">The input's client input ID, when it has one.</param>
/// <param name="AuthorId">The stable ID of the input's author, when known.</param>
/// <param name="AuthorName">The display name of the input's author, when known.</param>
public sealed record AgentTurnInput(
    string? ClientInputId,
    string? AuthorId = null,
    string? AuthorName = null);

/// <summary>
/// Describes the terminal outcome of a thread input execution.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<ThreadExecutionOutcome>))]
public enum ThreadExecutionOutcome
{
    Succeeded,
    Failed,
    Cancelled
}

/// <summary>Serializable failure information for a failed thread execution.</summary>
/// <param name="Type">The stable exception or error type name.</param>
/// <param name="Message">The human-readable failure message.</param>
public sealed record ThreadExecutionError
{
    /// <summary>Creates validated failure information for a thread execution.</summary>
    public ThreadExecutionError(string type, string message)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(type);
        ArgumentException.ThrowIfNullOrWhiteSpace(message);
        Type = type;
        Message = message;
    }

    /// <summary>Gets the stable exception or error type name.</summary>
    public string Type { get; init; }

    /// <summary>Gets the human-readable failure message.</summary>
    public string Message { get; init; }
}

/// <summary>
/// Emitted after a submitted input has reached a terminal outcome and leaves its execution slot.
/// </summary>
[HPD.Agent.Serialization.DurableEvent(Required = true)]
[HPD.Agent.Serialization.EventType("THREAD_EXECUTION_FINISHED")]
public sealed record ThreadExecutionFinishedEvent : AgentThreadEvent
{
    /// <summary>Creates a validated terminal execution fact.</summary>
    public ThreadExecutionFinishedEvent(
        string threadExecutionId,
        string agentId,
        ThreadExecutionOutcome outcome,
        DateTimeOffset finishedAt,
        ThreadExecutionError? error = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(threadExecutionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        if (!Enum.IsDefined(outcome))
            throw new ArgumentOutOfRangeException(nameof(outcome));
        if ((outcome == ThreadExecutionOutcome.Failed) != (error is not null))
        {
            throw new ArgumentException(
                "Failed executions require error details, and non-failed executions cannot carry them.",
                nameof(error));
        }

        ThreadExecutionId = threadExecutionId;
        AgentId = agentId;
        Outcome = outcome;
        FinishedAt = finishedAt;
        Error = error;
    }

    /// <summary>Gets the execution identifier correlated with the corresponding start fact.</summary>
    [AllowNull]
    public override string ThreadExecutionId { get; init; }

    /// <summary>Gets the agent that executed the accepted input.</summary>
    public string AgentId { get; init; }

    /// <summary>Gets the terminal outcome reported by the execution owner.</summary>
    public ThreadExecutionOutcome Outcome { get; init; }

    /// <summary>Gets when the input left active execution.</summary>
    public DateTimeOffset FinishedAt { get; init; }

    /// <summary>Gets failure details when <see cref="Outcome"/> is <see cref="ThreadExecutionOutcome.Failed"/>.</summary>
    public ThreadExecutionError? Error { get; init; }

    public override HPD.Events.EventKind Kind { get; init; } = HPD.Events.EventKind.Lifecycle;
    public override EventChannel Channel { get; init; } = EventChannel.Control;
}

/// <summary>
/// Records a parent delegation to a durable child thread, including its resolved context
/// and invocation-mode decisions.
/// </summary>
[HPD.Agent.Serialization.DurableEvent]
[HPD.Agent.Serialization.EventType("SUBAGENT_INVOCATION_STARTED")]
public sealed record SubAgentInvocationStartedEvent(
    string InvocationId,
    string ParentToolCallId,
    string ChildAgentId,
    string ChildSessionId,
    string ChildThreadId,
    string RoleName,
    SubAgentContextPolicy ContextPolicy,
    AgentInvocationMode Mode) : AgentSubAgentEvent
{
    public override HPD.Events.EventKind Kind { get; init; } = HPD.Events.EventKind.Lifecycle;
    public override EventChannel Channel { get; init; } = EventChannel.Control;
}

/// <summary>Records successful completion of one parent-to-child delegation.</summary>
[HPD.Agent.Serialization.DurableEvent]
[HPD.Agent.Serialization.EventType("SUBAGENT_INVOCATION_COMPLETED")]
public sealed record SubAgentInvocationCompletedEvent(string InvocationId, string? Summary) : AgentSubAgentEvent
{
    public override HPD.Events.EventKind Kind { get; init; } = HPD.Events.EventKind.Lifecycle;
    public override EventChannel Channel { get; init; } = EventChannel.Control;
}

/// <summary>Records failure of one parent-to-child delegation.</summary>
[HPD.Agent.Serialization.DurableEvent]
[HPD.Agent.Serialization.EventType("SUBAGENT_INVOCATION_FAILED")]
public sealed record SubAgentInvocationFailedEvent(string InvocationId, string ErrorType, string Message) : AgentSubAgentEvent
{
    public override HPD.Events.EventKind Kind { get; init; } = HPD.Events.EventKind.Lifecycle;
    public override EventChannel Channel { get; init; } = EventChannel.Control;
}

/// <summary>Records cancellation of one parent-to-child delegation.</summary>
[HPD.Agent.Serialization.DurableEvent]
[HPD.Agent.Serialization.EventType("SUBAGENT_INVOCATION_CANCELLED")]
public sealed record SubAgentInvocationCancelledEvent(string InvocationId, string? Reason) : AgentSubAgentEvent
{
    public override HPD.Events.EventKind Kind { get; init; } = HPD.Events.EventKind.Lifecycle;
    public override EventChannel Channel { get; init; } = EventChannel.Control;
}

/// <summary>
/// User message input sent into an agent turn. When <see cref="Messages"/> is empty,
/// the agent resumes the scoped thread using existing history and the supplied run config.
/// </summary>
[HPD.Agent.Serialization.AgentInput]
public sealed record UserMessagesInputEvent : AgentInputEvent
{
    /// <summary>Messages to add for this turn. Empty means resume the scoped thread.</summary>
    public IReadOnlyList<ChatMessage> Messages { get; init; } = Array.Empty<ChatMessage>();

    /// <inheritdoc />
    protected internal override IReadOnlyList<ChatMessage> UserMessages => Messages;

    /// <summary>
    /// For a follow-up turn of messages an ended turn accepted but never read: each joined input, in the order it
    /// joined. The turn answers every one of them.
    /// </summary>
    [JsonIgnore]
    internal IReadOnlyList<AcceptedTurnContinuation>? JoinedInputs { get; init; }

    /// <summary>Process-local session scope for in-memory integrations.</summary>
    [JsonIgnore]
    public Session? Session { get; init; }

    /// <summary>Process-local thread scope for in-memory integrations.</summary>
    [JsonIgnore]
    public Thread? Thread { get; init; }

}

/// <summary>Explicitly compacts the scoped thread without creating a user message or model turn.</summary>
[HPD.Agent.Serialization.AgentInput]
public sealed record CompactThreadInputEvent : AgentInputEvent
{
    public required ThreadCompactionRequest Request { get; init; }

    [JsonIgnore]
    public Session? Session { get; init; }

    [JsonIgnore]
    public Thread? Thread { get; init; }
}

#region Message Turn Events (Entire User Interaction)

/// <summary>
/// Emitted when a message turn starts (user sends message, agent begins processing)
/// This represents the START of the entire multi-step agent execution.
/// </summary>
[HPD.Agent.Serialization.DurableEvent(Required = true)]
[HPD.Agent.Serialization.EventType("MESSAGE_TURN_STARTED")]
public record MessageTurnStartedEvent : AgentTurnEvent
{
    [JsonConstructor]
    public MessageTurnStartedEvent(
        string MessageTurnId,
        string AgentId,
        string AgentName)
    {
        this.MessageTurnId = MessageTurnId;
        this.AgentId = AgentId;
        this.AgentName = AgentName;
    }

    public string MessageTurnId { get; init; }
    public string AgentId { get; init; }
    public string AgentName { get; init; }

    public override HPD.Events.EventKind Kind { get; init; } = HPD.Events.EventKind.Lifecycle;

    public int? InputMessageCount { get; init; }
    public bool? IsResume { get; init; }

    /// <summary>
    /// Gets the security settings of the run, or null when it has none of its own. Work the run causes keeps them after a restart too.
    /// </summary>
    public AgentSecuritySettings? Security { get; init; }

    /// <summary>
    /// Gets what the run's own environment settings take away, or null when that is nothing; <see cref="Place"/> says where it works. Work the run causes keeps them after a restart too.
    /// </summary>
    public EnvironmentSettings? Environment { get; init; }

    /// <summary>
    /// Gets where the run works, or null when nobody said and that is the runtime's default environment. Work the run causes stays there after a restart too.
    /// </summary>
    public RunPlace? Place { get; init; }

    /// <summary>
    /// Gets true when the run is not evaluated live, and null otherwise. Work the run causes is not evaluated after a restart either.
    /// </summary>
    public bool? EvaluationOff { get; init; }
}

/// <summary>
/// Emitted when a message turn completes successfully
/// This represents the END of the entire agent execution for this user message.
/// </summary>
[HPD.Agent.Serialization.DurableEvent(Required = true)]
[HPD.Agent.Serialization.EventType("MESSAGE_TURN_FINISHED")]
public record MessageTurnFinishedEvent : AgentTurnEvent
{
    [JsonConstructor]
    public MessageTurnFinishedEvent(
        string MessageTurnId,
        string AgentId,
        string AgentName,
        TimeSpan Duration,
        MessageTurnUsageSummary Usage)
    {
        this.MessageTurnId = MessageTurnId;
        this.AgentId = AgentId;
        this.AgentName = AgentName;
        this.Duration = Duration;
        this.Usage = Usage;
    }

    public string MessageTurnId { get; init; }
    public string AgentId { get; init; }
    public string AgentName { get; init; }
    public TimeSpan Duration { get; init; }
    public MessageTurnUsageSummary Usage { get; init; }

    public override HPD.Events.EventKind Kind { get; init; } = HPD.Events.EventKind.Lifecycle;

    public int? Iteration { get; init; }
    public string? TerminationReason { get; init; }
    public int? TurnMessageCount { get; init; }
}

/// <summary>
/// Emitted when an error occurs during message turn execution.
/// Error category is lazily computed from the exception using GenericErrorHandler.
/// </summary>
[HPD.Agent.Serialization.DurableEvent(Required = true)]
[HPD.Agent.Serialization.EventType("MESSAGE_TURN_ERROR")]
public record MessageTurnErrorEvent : AgentTurnEvent, IErrorEvent
{
    /// <summary>Creates a serializable error event without a live exception.</summary>
    [System.Text.Json.Serialization.JsonConstructor]
    public MessageTurnErrorEvent(
        string MessageTurnId,
        string ErrorMessage,
        MessageTurnUsageSummary Usage)
        : this(MessageTurnId, ErrorMessage, Usage, Exception: null)
    {
    }

    public MessageTurnErrorEvent(
        string MessageTurnId,
        string ErrorMessage,
        MessageTurnUsageSummary Usage,
        Exception? Exception = null)
    {
        this.MessageTurnId = MessageTurnId;
        this.ErrorMessage = ErrorMessage;
        this.Usage = Usage;
        ErrorException = Exception;
        ClientSetup = (Exception as Providers.IClientSetupFailure)?.Diagnostic;
    }

    public string MessageTurnId { get; init; }
    public string ErrorMessage { get; init; }
    public MessageTurnUsageSummary Usage { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    internal Exception? ErrorException { get; init; }

    Exception? IErrorEvent.Exception => ErrorException;

    public override HPD.Events.EventKind Kind { get; init; } = HPD.Events.EventKind.Control;

    public string? AgentId { get; init; }
    public string? AgentName { get; init; }
    public string? ErrorType { get; init; }

    /// <summary>Safe structured details when client setup prevented this turn.</summary>
    public Providers.ClientSetupDiagnostic? ClientSetup { get; init; }

    /// <summary>Trusted cancellation provenance, retained for replay and recovery.</summary>
    public AgentInputCancellation? Cancellation { get; init; }

    // Lazy-computed error details from the exception
    private ErrorHandling.ProviderErrorDetails? _errorDetails;
    private bool _errorDetailsParsed;

    private ErrorHandling.ProviderErrorDetails? GetErrorDetails()
    {
        if (!_errorDetailsParsed)
        {
            _errorDetailsParsed = true;
            if (ErrorException is not null)
            {
                var handler = new ErrorHandling.GenericErrorHandler();
                _errorDetails = handler.ParseError(ErrorException);
            }
        }
        return _errorDetails;
    }

    /// <summary>
    /// Error category lazily computed from the exception.
    /// Uses GenericErrorHandler to classify the error.
    /// </summary>
    private ErrorHandling.ErrorCategory? _committedCategory;
    /// <summary>Gets the committed classification, preserved across journal hydration.</summary>
    public ErrorHandling.ErrorCategory? Category
    {
        get => _committedCategory ?? GetErrorDetails()?.Category;
        init => _committedCategory = value;
    }

    private string? _committedCode;
    /// <summary>
    /// The code the provider gave, or the environment when the category is <see cref="ErrorHandling.ErrorCategory.Environment"/>; null without
    /// one. It is kept with the event, like the category.
    /// </summary>
    public string? ErrorCode
    {
        get => _committedCode ?? GetErrorDetails()?.ErrorCode;
        init => _committedCode = value;
    }

    /// <summary>
    /// Whether this is a model not found error.
    /// </summary>
    [JsonIgnore]
    public bool IsModelNotFound => Category == ErrorHandling.ErrorCategory.ModelNotFound;

    /// <summary>
    /// Whether this error is retryable.
    /// </summary>
    [JsonIgnore]
    public bool IsRetryable => Category is
        ErrorHandling.ErrorCategory.RateLimitRetryable or
        ErrorHandling.ErrorCategory.ServerError or
        ErrorHandling.ErrorCategory.Transient;
}

#endregion

#region Agent Turn Events (Single LLM Call Within Message Turn)

/// <summary>
/// Emitted when an agent turn starts (single LLM call within the agentic loop)
/// An agent turn represents one iteration where the LLM processes messages and responds.
/// Multiple agent turns may occur in one message turn when tools are called.
/// </summary>
[HPD.Agent.Serialization.EventType("AGENT_TURN_STARTED")]
public record AgentTurnStartedEvent(int Iteration) : AgentTurnEvent
{
    public override HPD.Events.EventKind Kind { get; init; } = HPD.Events.EventKind.Lifecycle;
}

/// <summary>
/// Emitted when an agent turn completes.
/// An agent turn represents one completed model call within the enclosing message turn.
/// <see cref="Anchor"/> describes the request of a succeeded chat call so its reported input size can anchor later
/// context measurement; it is null for failed, cancelled, realtime and continuation attempts.
/// </summary>
[HPD.Agent.Serialization.DurableEvent(Required = true)]
[HPD.Agent.Serialization.EventType("AGENT_TURN_FINISHED")]
public record AgentTurnFinishedEvent(
    string MessageTurnId,
    int Iteration,
    string ProviderAttemptId,
    string? ProviderRequestId,
    int Attempt,
    ProviderClientFamily Family,
    ProviderOperationOutcome Outcome,
    UsageDetails? Usage,
    string? ProviderKey,
    string? ModelId,
    string? ResponseId,
    ProviderAttemptKind AttemptKind,
    ContextAnchor? Anchor) : AgentTurnEvent
{
    public override HPD.Events.EventKind Kind { get; init; } = HPD.Events.EventKind.Lifecycle;
}

[HPD.Agent.Serialization.DurableEvent(Required = true)]
[HPD.Agent.Serialization.EventType("PROVIDER_OPERATION_USAGE")]
public sealed record ProviderOperationUsageEvent(
    string MessageTurnId,
    string ProviderAttemptId,
    string? ProviderRequestId,
    int Attempt,
    ProviderOperationKind OperationKind,
    ProviderClientFamily Family,
    ProviderOperationOutcome Outcome,
    UsageDetails? Usage,
    string? ProviderKey,
    string? ModelId,
    string? ResponseId) : AgentProviderEvent
{
    public override HPD.Events.EventKind Kind { get; init; } = HPD.Events.EventKind.Lifecycle;
}

[HPD.Agent.Serialization.EventType("PROVIDER_VALUATION_OBSERVATION")]
public sealed record ProviderValuationObservationEvent(
    string MessageTurnId,
    string SourceEventId,
    ProviderValuationObservation Observation) : AgentProviderEvent
{
    public override HPD.Events.EventKind Kind { get; init; } = HPD.Events.EventKind.Diagnostic;
}

/// <summary>Emitted before all dynamic capability sources are reconciled.</summary>
[HPD.Agent.Serialization.EventType("AGENT_CAPABILITY_REFRESH_STARTED")]
public sealed record AgentCapabilityRefreshStartedEvent(long CurrentEpoch, string Reason) : AgentCapabilityEvent;

/// <summary>Emitted after a complete validated capability epoch is published.</summary>
[HPD.Agent.Serialization.DurableEvent(Required = true)]
[HPD.Agent.Serialization.EventType("AGENT_CAPABILITY_REFRESH_PUBLISHED")]
public sealed record AgentCapabilityRefreshPublishedEvent(
    long PreviousEpoch,
    long NewEpoch,
    string Reason) : AgentCapabilityEvent;

/// <summary>Emitted when a complete capability candidate is rejected and the prior epoch remains active.</summary>
[HPD.Agent.Serialization.DurableEvent(Required = true)]
[HPD.Agent.Serialization.EventType("AGENT_CAPABILITY_REFRESH_REJECTED")]
public sealed record AgentCapabilityRefreshRejectedEvent(
    long RetainedEpoch,
    string Error,
    string Reason) : AgentCapabilityEvent, IErrorEvent
{
    /// <inheritdoc />
    [JsonIgnore]
    public string ErrorMessage => Error;

    Exception? IErrorEvent.Exception => null;
}

/// <summary>Emitted when one immutable effective capability surface is pinned for a turn.</summary>
[HPD.Agent.Serialization.DurableEvent(Required = true)]
[HPD.Agent.Serialization.EventType("AGENT_TURN_CAPABILITIES_PINNED")]
public sealed record AgentTurnCapabilitiesPinnedEvent : AgentCapabilityEvent
{
    /// <summary>Gets the complete stable identity of the effective surface.</summary>
    public required AgentTurnCapabilityIdentity Identity { get; init; }
}

/// <summary>Emitted before a skill resolves its authoritative instructions.</summary>
[HPD.Agent.Serialization.EventType("SKILL_ACTIVATION_STARTED")]
public sealed record SkillActivationStartedEvent(CapabilityId CapabilityId, string Name) : AgentSkillEvent;

/// <summary>Emitted after skill instructions resolve successfully.</summary>
[HPD.Agent.Serialization.EventType("SKILL_ACTIVATED")]
public sealed record SkillActivatedEvent(
    CapabilityId CapabilityId,
    string Name,
    int RevealedCapabilityCount,
    SkillActivationLifetime Lifetime) : AgentSkillEvent;

/// <summary>Emitted when skill instruction resolution fails.</summary>
[HPD.Agent.Serialization.EventType("SKILL_ACTIVATION_FAILED")]
public sealed record SkillActivationFailedEvent(
    CapabilityId CapabilityId,
    string Name,
    string ErrorType) : AgentSkillEvent, IErrorEvent
{
    /// <inheritdoc />
    [JsonIgnore]
    public string ErrorMessage => "Skill activation failed.";

    Exception? IErrorEvent.Exception => null;
}

/// <summary>Emitted before a model-visible skill resource is read.</summary>
[HPD.Agent.Serialization.EventType("SKILL_RESOURCE_READ_STARTED")]
public sealed record SkillResourceReadStartedEvent(CapabilityId CapabilityId, string Name) : AgentSkillEvent;

/// <summary>Emitted after a model-visible skill resource is read.</summary>
[HPD.Agent.Serialization.EventType("SKILL_RESOURCE_READ_COMPLETED")]
public sealed record SkillResourceReadCompletedEvent(CapabilityId CapabilityId, string Name) : AgentSkillEvent;

/// <summary>Emitted when a skill resource read fails.</summary>
[HPD.Agent.Serialization.EventType("SKILL_RESOURCE_READ_FAILED")]
public sealed record SkillResourceReadFailedEvent(
    CapabilityId CapabilityId,
    string Name,
    string ErrorType) : AgentSkillEvent, IErrorEvent
{
    /// <inheritdoc />
    [JsonIgnore]
    public string ErrorMessage => "Skill resource read failed.";

    Exception? IErrorEvent.Exception => null;
}

/// <summary>Emitted before an external skill script runner starts.</summary>
[HPD.Agent.Serialization.EventType("SKILL_SCRIPT_STARTED")]
public sealed record SkillScriptStartedEvent(
    CapabilityId CapabilityId,
    string Name,
    string Runner) : AgentSkillEvent;

/// <summary>Emitted after an external skill script runner completes.</summary>
[HPD.Agent.Serialization.EventType("SKILL_SCRIPT_COMPLETED")]
public sealed record SkillScriptCompletedEvent(CapabilityId CapabilityId, string Name) : AgentSkillEvent;

/// <summary>Emitted when external skill script execution fails.</summary>
[HPD.Agent.Serialization.EventType("SKILL_SCRIPT_FAILED")]
public sealed record SkillScriptFailedEvent(
    CapabilityId CapabilityId,
    string Name,
    SkillScriptErrorCategory Category) : AgentSkillEvent, IErrorEvent
{
    /// <inheritdoc />
    [JsonIgnore]
    public string ErrorMessage => "Skill script execution failed.";

    Exception? IErrorEvent.Exception => null;
}

/// <summary>Emitted when an external skill script exceeds its configured timeout.</summary>
[HPD.Agent.Serialization.EventType("SKILL_SCRIPT_TIMED_OUT")]
public sealed record SkillScriptTimedOutEvent(CapabilityId CapabilityId, string Name) : AgentSkillEvent, IErrorEvent
{
    /// <inheritdoc />
    [JsonIgnore]
    public string ErrorMessage => "Skill script execution timed out.";

    Exception? IErrorEvent.Exception => null;
}

/// <summary>
/// Emitted during agent execution to expose internal state for testing/debugging.
/// NOT intended for production use - only for characterization tests and debugging.
/// </summary>
[HPD.Agent.Serialization.EventType("STATE_SNAPSHOT")]
public record StateSnapshotEvent(
    int CurrentIteration,
    int MaxIterations,
    bool IsTerminated,
    string? TerminationReason,
    int ConsecutiveErrorCount,
    List<string> CompletedFunctions,
    string AgentName) : AgentDiagnosticEvent
{
    public override HPD.Events.EventKind Kind { get; init; } = HPD.Events.EventKind.Diagnostic;
}

#endregion

#region Content Events (Within an Agent Turn)

/// <summary>
/// Emitted when the agent starts producing text content
/// </summary>
[HPD.Agent.Serialization.DurableEvent(Required = true)]
[HPD.Agent.Serialization.EventType("TEXT_MESSAGE_START")]
public record TextMessageStartEvent(
    string MessageId,
    string Role,
    AgentMessageSource Source = AgentMessageSource.Unspecified,
    AgentMessageVisibility Visibility = AgentMessageVisibility.Transcript,
    AgentMessagePersistence Persistence = AgentMessagePersistence.ThreadHistory,
    string? AuthorName = null,
    DateTimeOffset? CreatedAt = null,
    string? ClientInputId = null,
    AdditionalPropertiesDictionary? AdditionalProperties = null) : AgentTextEvent
{
    /// <summary>The message turn that produced this content, when one did.</summary>
    public string? MessageTurnId { get; init; }

    public override EventChannel Channel { get; init; } = EventChannel.Streaming;
}

/// <summary>
/// Emitted when the agent produces text content (streaming delta)
/// </summary>
[HPD.Agent.Serialization.DurableEvent(Required = true)]
[HPD.Agent.Serialization.EventType("TEXT_DELTA")]
public record TextDeltaEvent(string Text, string MessageId) : AgentTextEvent
{
    /// <summary>The message turn that produced this content, when one did.</summary>
    public string? MessageTurnId { get; init; }

    public override EventChannel Channel { get; init; } = EventChannel.Streaming;
}

/// <summary>
/// Emitted when the agent finishes producing text content
/// </summary>
[HPD.Agent.Serialization.DurableEvent(Required = true)]
[HPD.Agent.Serialization.EventType("TEXT_MESSAGE_END")]
public record TextMessageEndEvent(string MessageId) : AgentTextEvent
{
    /// <summary>The message turn that produced this content, when one did.</summary>
    public string? MessageTurnId { get; init; }

    public override EventChannel Channel { get; init; } = EventChannel.Streaming;
}

/// <summary>Durably replaces the complete snapshot of an existing thread message.</summary>
[HPD.Agent.Serialization.DurableEvent(Required = true)]
[HPD.Agent.Serialization.EventType("THREAD_MESSAGE_REPLACED")]
public sealed record ThreadMessageReplacedEvent(
    string MessageId,
    ChatMessage Replacement,
    string Reason) : AgentThreadEvent;

/// <summary>
/// Outbound, lean projection of a user input into the transcript stream.
/// Emitted once per user message at commit time. Carries only the transcript
/// facts needed to render the user bubble; never the AgentInputEvent (RunConfig,
/// ClientInputId, etc.). Consumers that render a user bubble MUST handle this
/// type; consumers that only render agent output may ignore it.
/// <see cref="AuthorName"/> and <see cref="AuthorId"/> name who sent the message, when set.
/// </summary>
[HPD.Agent.Serialization.DurableEvent(Required = true)]
[HPD.Agent.Serialization.EventType("USER_MESSAGE")]
public sealed record UserMessageEvent(
    string Text,
    string MessageId,
    string? AuthorName = null,
    string? AuthorId = null) : AgentTextEvent
{
    /// <summary>The message turn that produced this content, when one did.</summary>
    public string? MessageTurnId { get; init; }

    public override EventChannel Channel { get; init; } = EventChannel.Streaming;
}

/// <summary>
/// Emitted when a user's audio input has a new partial transcript (from a realtime provider, or a call's speech to
/// text). <c>Text</c> is the message's transcript so far, from its start, not an increment: a reader shows
/// the latest one.
/// </summary>
[HPD.Agent.Serialization.DurableEvent(Required = true)]
[HPD.Agent.Serialization.EventType("USER_AUDIO_TRANSCRIPT_DELTA")]
public sealed record UserAudioTranscriptDeltaEvent(
    string Text,
    string MessageId,
    string? ProviderItemId = null,
    int? ContentIndex = null) : AgentTranscriptEvent
{
    public override EventChannel Channel { get; init; } = EventChannel.Streaming;
}

/// <summary>
/// Emitted when a realtime provider finalizes a user input transcript.
/// </summary>
[HPD.Agent.Serialization.DurableEvent(Required = true)]
[HPD.Agent.Serialization.EventType("USER_AUDIO_TRANSCRIPT_COMPLETED")]
public sealed record UserAudioTranscriptCompletedEvent(
    string Text,
    string MessageId,
    string? ProviderItemId = null,
    int? ContentIndex = null) : AgentTranscriptEvent
{
    public override EventChannel Channel { get; init; } = EventChannel.Streaming;
}

/// <summary>
/// Emitted when realtime user input transcription fails.
/// </summary>
[HPD.Agent.Serialization.DurableEvent(Required = true)]
[HPD.Agent.Serialization.EventType("USER_AUDIO_TRANSCRIPT_FAILED")]
public sealed record UserAudioTranscriptFailedEvent(
    string MessageId,
    string ErrorMessage,
    string? ProviderItemId = null,
    int? ContentIndex = null,
    ErrorHandling.ProviderErrorInfo? Error = null) : AgentTranscriptEvent, IErrorEvent
{
    public override EventChannel Channel { get; init; } = EventChannel.Streaming;

    Exception? IErrorEvent.Exception => null;

    /// <summary>Gets the stable provider error code when structured details are available.</summary>
    [JsonIgnore]
    public string? ErrorCode => Error?.Code;

    /// <summary>Gets whether the transcription can be retried without configuration changes.</summary>
    [JsonIgnore]
    public bool IsRetryable => Error?.IsRetryable ?? false;

    /// <summary>Gets the normalized failure category when structured details are available.</summary>
    [JsonIgnore]
    public ErrorHandling.ErrorCategory? Category => Error?.Category;
}

/// <summary>
/// A piece of the speech a realtime model produced for an assistant message, passed through live so a call can play
/// it. Live only: never written to the thread's history, where the message's text is its transcript.
/// </summary>
/// <param name="MessageId">The assistant message the speech belongs to.</param>
/// <param name="Audio">The audio bytes, in <paramref name="MediaType"/>; empty on the final piece.</param>
/// <param name="MediaType">
/// The audio's media type, such as <c>audio/pcm;rate=24000</c> (16-bit little-endian mono), or null when the provider
/// does not say.
/// </param>
/// <param name="ResponseId">The provider's response the audio belongs to, when it says.</param>
/// <param name="IsFinal">True on the last piece of the response's audio.</param>
[HPD.Agent.Serialization.EventType("ASSISTANT_AUDIO_DELTA")]
public sealed record AssistantAudioDeltaEvent(
    string MessageId,
    byte[] Audio,
    string? MediaType = null,
    string? ResponseId = null,
    bool IsFinal = false) : AgentEvent
{
    public override EventChannel Channel { get; init; } = EventChannel.Streaming;
}

#endregion

#region Reasoning Events (For reasoning-capable models like o1, DeepSeek-R1)

/// <summary>
/// Emitted when the agent starts producing reasoning content.
/// Reasoning is extended thinking used by models like o1, DeepSeek-R1.
/// </summary>
[HPD.Agent.Serialization.DurableEvent(Required = true)]
[HPD.Agent.Serialization.EventType("REASONING_MESSAGE_START")]
public record ReasoningMessageStartEvent(string MessageId, string Role) : AgentReasoningEvent
{
    /// <summary>The provider and backend whose model thought this, when known. Thinking goes back only to them.</summary>
    public string? Origin { get; init; }

    /// <summary>The message turn that produced this content, when one did.</summary>
    public string? MessageTurnId { get; init; }

    public override EventChannel Channel { get; init; } = EventChannel.Streaming;
}

/// <summary>
/// Emitted when the agent produces reasoning content (streaming delta).
/// </summary>
[HPD.Agent.Serialization.DurableEvent(Required = true)]
[HPD.Agent.Serialization.EventType("REASONING_DELTA")]
public record ReasoningDeltaEvent(string Text, string MessageId, string? ProtectedData = null) : AgentReasoningEvent
{
    /// <summary>The message turn that produced this content, when one did.</summary>
    public string? MessageTurnId { get; init; }

    public override EventChannel Channel { get; init; } = EventChannel.Streaming;
}

/// <summary>
/// Emitted when the agent finishes producing reasoning content.
/// </summary>
[HPD.Agent.Serialization.DurableEvent(Required = true)]
[HPD.Agent.Serialization.EventType("REASONING_MESSAGE_END")]
public record ReasoningMessageEndEvent(string MessageId) : AgentReasoningEvent
{
    /// <summary>The message turn that produced this content, when one did.</summary>
    public string? MessageTurnId { get; init; }

    public override EventChannel Channel { get; init; } = EventChannel.Streaming;
}

#endregion

#region Tool Events

/// <summary>
/// Indicates the kind of capability behind a tool call.
/// </summary>
[System.Text.Json.Serialization.JsonConverter(typeof(System.Text.Json.Serialization.JsonStringEnumConverter<ToolCallType>))]
public enum ToolCallType
{
    /// <summary>A standard [AIFunction] method.</summary>
    Function,
    /// <summary>A [Skill] container that expands to constituent functions.</summary>
    Skill,
    /// <summary>A [SubAgent] that delegates to another agent.</summary>
    SubAgent,
    /// <summary>A [Workflow] tool that runs a graph of agents and steps.</summary>
    Workflow,
    /// <summary>A tool exposed by an [McpServer].</summary>
    McpServer,
    /// <summary>A function generated from an [OpenApi] spec.</summary>
    OpenApi,
}

/// <summary>
/// Emitted when the agent requests a tool call
/// </summary>
[HPD.Agent.Serialization.DurableEvent(Required = true)]
[HPD.Agent.Serialization.EventType("TOOL_CALL_START")]
public record ToolCallStartEvent(
    string CallId,
    string Name,
    string MessageId,
    string? ToolHarnessName = null,
    ToolCallType? CallType = null) : AgentToolEvent
{
    /// <summary>The message turn that produced this content, when one did.</summary>
    public string? MessageTurnId { get; init; }

    public override HPD.Events.EventKind Kind { get; init; } = HPD.Events.EventKind.Lifecycle;
}

/// <summary>
/// Emitted when a tool call's arguments are fully available
/// </summary>
[HPD.Agent.Serialization.DurableEvent(Required = true)]
[HPD.Agent.Serialization.EventType("TOOL_CALL_ARGS")]
public record ToolCallArgsEvent(string CallId, string ArgsJson) : AgentToolEvent
{
    /// <summary>The message turn that produced this content, when one did.</summary>
    public string? MessageTurnId { get; init; }

    public override EventChannel Channel { get; init; } = EventChannel.Streaming;
}

/// <summary>
/// Emitted when a tool call completes execution and the assistant function call is complete.
/// </summary>
[HPD.Agent.Serialization.DurableEvent(Required = true)]
[HPD.Agent.Serialization.EventType("TOOL_CALL_END")]
public record ToolCallEndEvent(
    string CallId,
    string MessageId,
    string Name,
    string ArgsJson) : AgentToolEvent
{
    /// <summary>The message turn that produced this content, when one did.</summary>
    public string? MessageTurnId { get; init; }

    public override HPD.Events.EventKind Kind { get; init; } = HPD.Events.EventKind.Lifecycle;
}

/// <summary>
/// Emitted when a tool call result is available
/// </summary>
[HPD.Agent.Serialization.DurableEvent(Required = true)]
[HPD.Agent.Serialization.EventType("TOOL_CALL_RESULT")]
public record ToolCallResultEvent(
    string CallId,
    ToolResultPayload Result,
    string? ToolHarnessName = null,
    ToolCallType? CallType = null,
    string? Name = null) : AgentToolEvent
{
    /// <summary>The message turn that produced this content, when one did.</summary>
    public string? MessageTurnId { get; init; }

    public override HPD.Events.EventKind Kind { get; init; } = HPD.Events.EventKind.Lifecycle;

    public string? MessageId { get; init; }

    /// <summary>
    /// How the call ended. A client shows the call as succeeded, failed, denied, timed out and so on from this,
    /// never by reading <see cref="Result"/>, which holds what the model was given.
    /// </summary>
    public required FunctionInvocationDisposition Disposition { get; init; }

    /// <summary>A stable, machine-readable reason for <see cref="Disposition"/> (for example <c>permission_denied</c>), or null.</summary>
    public string? DispositionReasonCode { get; init; }
}

/// <summary>
/// Serializable event-facing projection of a tool result.
/// </summary>
public sealed record ToolResultPayload(
    string? Text = null,
    JsonElement? Json = null,
    IReadOnlyList<ClientTools.IToolResultContent>? Content = null,
    string? ResultType = null)
{
    internal static ToolResultPayload FromResult(object? result)
    {
        if (result is ToolResultPayload payload)
            return payload;

        if (result is null)
            return new ToolResultPayload(Json: JsonSerializer.SerializeToElement((object?)null, HPDJsonContext.Default.Object));

        var resultType = result.GetType().FullName;

        return result switch
        {
            string text => new ToolResultPayload(
                Text: text,
                Json: JsonSerializer.SerializeToElement(text, HPDJsonContext.Default.String),
                ResultType: resultType),

            JsonElement json => new ToolResultPayload(
                Text: json.GetRawText(),
                Json: json.Clone(),
                ResultType: resultType),

            ValidationErrorResponse validation => new ToolResultPayload(
                Text: JsonSerializer.Serialize(validation, HPDJsonContext.Default.ValidationErrorResponse),
                Json: JsonSerializer.SerializeToElement(validation, HPDJsonContext.Default.ValidationErrorResponse),
                ResultType: resultType),

            ClientTools.TextContent textContent => new ToolResultPayload(
                Text: textContent.Text,
                Json: JsonSerializer.SerializeToElement(textContent.Text, HPDJsonContext.Default.String),
                Content: [textContent],
                ResultType: resultType),

            ClientTools.JsonContent jsonContent => new ToolResultPayload(
                Text: jsonContent.Value.GetRawText(),
                Json: jsonContent.Value.Clone(),
                Content: [jsonContent],
                ResultType: resultType),

            ClientTools.IToolResultContent content => new ToolResultPayload(
                Text: ContentToText([content]),
                Content: [content],
                ResultType: resultType),

            IEnumerable<ClientTools.IToolResultContent> contents => FromContent(contents.ToArray(), resultType),

            _ => Unsupported(resultType)
        };
    }

    private static ToolResultPayload Unsupported(string? resultType)
    {
        var error = new ToolResultError(
            "tool_result_unrepresentable",
            $"Tool result type '{resultType ?? "unknown"}' escaped canonical normalization.");
        var json = JsonSerializer.SerializeToElement(error, HPDJsonContext.Default.ToolResultError);
        return new ToolResultPayload(
            Text: json.GetRawText(),
            Json: json,
            ResultType: typeof(ToolResultError).FullName);
    }

    private static ToolResultPayload FromContent(
        IReadOnlyList<ClientTools.IToolResultContent> content,
        string? resultType)
    {
        if (content.Count == 1)
        {
            if (content[0] is ClientTools.TextContent text)
            {
                return new ToolResultPayload(
                    Text: text.Text,
                    Json: JsonSerializer.SerializeToElement(text.Text, HPDJsonContext.Default.String),
                    Content: content,
                    ResultType: resultType);
            }

            if (content[0] is ClientTools.JsonContent json)
            {
                return new ToolResultPayload(
                    Text: json.Value.GetRawText(),
                    Json: json.Value.Clone(),
                    Content: content,
                    ResultType: resultType);
            }
        }

        return new ToolResultPayload(
            Text: ContentToText(content),
            Content: content,
            ResultType: resultType);
    }

    private static string? ContentToText(IReadOnlyList<ClientTools.IToolResultContent> content)
    {
        if (content.Count == 0)
            return null;

        if (content.Count == 1)
        {
            return content[0] switch
            {
                ClientTools.TextContent text => text.Text,
                ClientTools.JsonContent json => json.Value.GetRawText(),
                ClientTools.BinaryContent binary => binary.Filename ?? binary.Id ?? binary.Url ?? binary.MimeType,
                _ => null
            };
        }

        return JsonSerializer.Serialize(content, AgentEventJsonContext.Default.IReadOnlyListIToolResultContent);
    }
}

 /// <summary>Emitted exactly once when an operation becomes authoritative in its owning thread.</summary>
[HPD.Agent.Serialization.DurableEvent(Required = true)]
[HPD.Agent.Serialization.EventType("AGENT_OPERATION_REGISTERED")]
public sealed record AgentOperationRegisteredEvent : AgentOperationEvent
{
    /// <inheritdoc />
    public override HPD.Events.EventKind Kind { get; init; } = HPD.Events.EventKind.Lifecycle;

    /// <summary>Gets the complete initial operation snapshot.</summary>
    public required AgentOperationSnapshot Operation { get; init; }
}

/// <summary>Emitted once for each committed, version-checked operation transition.</summary>
[HPD.Agent.Serialization.DurableEvent(Required = true)]
[HPD.Agent.Serialization.EventType("AGENT_OPERATION_TRANSITIONED")]
public sealed record AgentOperationTransitionedEvent : AgentOperationEvent
{
    /// <inheritdoc />
    public override HPD.Events.EventKind Kind { get; init; } = HPD.Events.EventKind.Lifecycle;

    /// <summary>Gets the operation identifier.</summary>
    public required string OperationId { get; init; }

    /// <summary>Gets the version replaced by this transition.</summary>
    public required long PreviousVersion { get; init; }

    /// <summary>Gets the complete snapshot after the transition.</summary>
    public required AgentOperationSnapshot Operation { get; init; }

    /// <summary>Gets the provider deduplication key when supplied.</summary>
    public string? ProviderDeduplicationKey { get; init; }
}

/// <summary>Durably records the bounded semantic facts used to execute a function call.</summary>
[HPD.Agent.Serialization.DurableEvent]
[HPD.Agent.Serialization.EventType("FUNCTION_INVOCATION_AUDITED")]
public sealed record FunctionInvocationAuditedEvent : AgentToolEvent
{
    /// <inheritdoc />
    public override HPD.Events.EventKind Kind { get; init; } = HPD.Events.EventKind.Diagnostic;

    /// <summary>Gets the immutable bounded invocation projection.</summary>
    public required FunctionInvocationAuditProjection Invocation { get; init; }
}

/// <summary>Records a ToolBody failure that occurred after an operation registration committed.</summary>
[HPD.Agent.Serialization.DurableEvent(Required = true)]
[HPD.Agent.Serialization.EventType("TOOL_BODY_OPERATION_COMMITTED_FAILURE")]
public sealed record ToolBodyOperationCommittedFailureEvent : AgentToolEvent
{
    /// <inheritdoc />
    public override HPD.Events.EventKind Kind { get; init; } = HPD.Events.EventKind.Lifecycle;

    /// <summary>Gets the bounded invocation projection.</summary>
    public required FunctionInvocationAuditProjection Invocation { get; init; }

    /// <summary>Gets the single committed operation receipt and call identity.</summary>
    public required CommittedToolBodyOperation CommittedOperation { get; init; }

    /// <summary>Gets the safe failure description.</summary>
    public required string ErrorMessage { get; init; }
}

/// <summary>Records a non-throwing failure while releasing an operation execution owner.</summary>
[HPD.Agent.Serialization.EventType("OPERATION_EXECUTION_OWNER_CLEANUP_FAILED")]
public sealed record OperationExecutionOwnerCleanupFailedEvent : AgentOperationEvent
{
    /// <inheritdoc />
    public override HPD.Events.EventKind Kind { get; init; } = HPD.Events.EventKind.Diagnostic;

    /// <summary>Gets the operation whose execution owner was being released.</summary>
    public required string OperationId { get; init; }

    /// <summary>Gets the bounded operation name.</summary>
    public required string OperationName { get; init; }

    /// <summary>Gets the bounded safe cleanup failure description.</summary>
    public required string ErrorMessage { get; init; }
}

 #endregion

#region Middleware Events

/// <summary>One durable, domain-neutral approval request with server-authored choices.</summary>
[HPD.Agent.Serialization.DurableEvent(Required = true)]
[HPD.Agent.Serialization.EventType("PERMISSION_REQUEST")]
public sealed record PermissionRequestEvent(
    string RequestId, string CallId, string SourceName, string PermissionDomain,
    string? Authority, string? Action, PermissionResource? PermissionResource,
    string? Reason, PermissionRisk? Risk, IReadOnlyList<PermissionChoice> Choices,
    PermissionEvidence? Evidence = null,
    PersistenceUnavailableReason? PersistenceUnavailableReason = null,
    string? FunctionName = null,
    JsonElement? Arguments = null)
    : AgentPermissionEvent, IAgentRequestEvent<PermissionResponseEvent>
{
    public override EventChannel Channel { get; init; } = EventChannel.Interactive;
    public override HPD.Events.EventKind Kind { get; init; } = HPD.Events.EventKind.Control;
    /// <summary>Gets function execution and input-preparation facts, when the request governs a function.</summary>
    public PermissionInvocationFacts? Invocation { get; init; }
}
[HPD.Agent.Serialization.DurableEvent(Required = true)]
[HPD.Agent.Serialization.EventType("PERMISSION_RESPONSE")]
public sealed record PermissionResponseEvent(string RequestId, string SourceName,
    string ChoiceId, string? Feedback = null) : AgentPermissionEvent, IAgentResponseEvent
{
    public override EventChannel Channel { get; init; } = EventChannel.Interactive;
    public override HPD.Events.EventKind Kind { get; init; } = HPD.Events.EventKind.Control;
    public override EventDirection Direction { get; init; } = EventDirection.Upstream;
}
[HPD.Agent.Serialization.DurableEvent(Required = true)]
[HPD.Agent.Serialization.EventType("PERMISSION_EVALUATED")]
public sealed record PermissionEvaluatedEvent(string RequestId, string CallId,
    string AgentId, string Domain, string Authority, string? Action,
    string PolicyDescriptorId, string OutcomeKind) : AgentPermissionEvent
{
    public override HPD.Events.EventKind Kind { get; init; } = HPD.Events.EventKind.Diagnostic;
}
[HPD.Agent.Serialization.DurableEvent(Required = true)]
[HPD.Agent.Serialization.EventType("PERMISSION_RESOLVED")]
public sealed record PermissionResolvedEvent(string RequestId, string CallId,
    string AgentId, string Domain, string? Authority, string? Action,
    string? PolicyDescriptorId, PermissionResource? PermissionResource,
    PermissionDecisionKind DecisionKind, string? ChoiceId, PermissionGrantSource DecisionSource,
    string? DenialReason = null) : AgentPermissionEvent
{
    public override HPD.Events.EventKind Kind { get; init; } = HPD.Events.EventKind.Diagnostic;
}

/// <summary>
/// Middleware reports an error (one-way, no response needed).
/// This is not a request event - it's just informational.
/// </summary>
[HPD.Agent.Serialization.DurableEvent]
[HPD.Agent.Serialization.EventType("MIDDLEWARE_ERROR")]
public record MiddlewareErrorEvent(
    string SourceName,
    string ErrorMessage) : AgentResilienceEvent, IErrorEvent
{
    public override HPD.Events.EventKind Kind { get; init; } = HPD.Events.EventKind.Control;

    /// <summary>
    /// The underlying exception. Not serialized.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    internal Exception? Exception { get; init; }

    Exception? IErrorEvent.Exception => Exception;
}

#endregion

#region Observability Events (Internal diagnostics)

/// <summary>
/// Marker interface to distinguish observability events from protocol events.
/// Observability events are designed for logging, metrics, and monitoring.
/// They are observed through HPD.Events subscriptions.
/// </summary>
public interface IObservabilityEvent { }

/// <summary>
/// Interface for events that represent errors or error conditions.
/// Provides a unified way to identify and handle error events across the system.
/// </summary>
/// <remarks>
/// Consumers can subscribe to all error events by filtering on this interface:
/// <code>
/// if (evt is IErrorEvent error)
/// {
///     logger.LogError(error.Exception, "{Message}", error.ErrorMessage);
/// }
/// </code>
/// </remarks>
public interface IErrorEvent
{
    /// <summary>
    /// Human-readable error message describing what went wrong.
    /// </summary>
    string ErrorMessage { get; }

    /// <summary>
    /// The underlying exception, if available. Not serialized — Exception is not STJ source-gen compatible.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    Exception? Exception { get; }
}

/// <summary>
/// Emitted when Collapsed tools visibility is determined for an iteration.
/// Contains full snapshot of what tools the LLM can see.
/// </summary>
[HPD.Agent.Serialization.EventType("COLLAPSED_TOOLS_VISIBLE")]
public record CollapsedToolsVisibleEvent(
    string AgentName,
    int Iteration,
    IReadOnlyList<string> VisibleToolNames,
    ImmutableHashSet<string> ExpandedToolHarnesses,
    ImmutableHashSet<string> ExpandedSkills,
    int TotalToolCount,
    DateTimeOffset Timestamp
) : AgentCapabilityEvent(Timestamp), IObservabilityEvent
{
    public override HPD.Events.EventKind Kind { get; init; } = HPD.Events.EventKind.Diagnostic;
}

/// <summary>
/// Emitted when a ToolHarness or skill container is expanded.
/// </summary>
[HPD.Agent.Serialization.EventType("CONTAINER_EXPANDED")]
public record ContainerExpandedEvent(
    string ContainerName,
    ContainerType ContainerType,
    IReadOnlyList<string> UnlockedFunctions,
    int Iteration,
    DateTimeOffset Timestamp
) : AgentCapabilityEvent(Timestamp), IObservabilityEvent
{
    public override HPD.Events.EventKind Kind { get; init; } = HPD.Events.EventKind.Diagnostic;
}

public enum ContainerType { ToolHarness, Skill }




/// <summary>
/// Emitted when an iteration starts with full state snapshot.
/// </summary>
[HPD.Agent.Serialization.EventType("ITERATION_START")]
public record IterationStartEvent(
    string AgentName,
    int Iteration,
    int MaxIterations,
    int CurrentMessageCount,
    int HistoryMessageCount,
    int TurnHistoryMessageCount,
    int CompletedFunctionsCount
) : AgentTurnEvent, IObservabilityEvent
{
    public override HPD.Events.EventKind Kind { get; init; } = HPD.Events.EventKind.Diagnostic;
}

/// <summary>
/// Emitted when circuit breaker is triggered.
/// </summary>
[HPD.Agent.Serialization.EventType("CIRCUIT_BREAKER_TRIGGERED")]
public record CircuitBreakerTriggeredEvent(
    string AgentName,
    string FunctionName,
    int ConsecutiveCount,
    int Iteration,
    DateTimeOffset Timestamp
) : AgentResilienceEvent(Timestamp), IObservabilityEvent
{
    public override EventChannel Channel { get; init; } = EventChannel.Control;
    public override HPD.Events.EventKind Kind { get; init; } = HPD.Events.EventKind.Control;
}

/// <summary>
/// Emitted when parallel tool execution starts.
/// </summary>
[HPD.Agent.Serialization.EventType("INTERNAL_PARALLEL_TOOL_EXECUTION")]
public record InternalParallelToolExecutionEvent(
    string AgentName,
    int Iteration,
    int ToolCount,
    int ParallelBatchSize,
    int ApprovedCount,
    int DeniedCount,
    TimeSpan Duration,
    TimeSpan? SemaphoreWaitDuration,
    bool IsParallel,
    DateTimeOffset Timestamp
) : AgentToolEvent(Timestamp), IObservabilityEvent
{
    public override HPD.Events.EventKind Kind { get; init; } = HPD.Events.EventKind.Diagnostic;
}

/// <summary>
/// Emitted when a function execution is being retried due to an error.
/// Emitted by FunctionRetryMiddleware for observability.
/// Error category is lazily computed from the live exception, or from the persisted
/// error message after the event has been rehydrated.
/// </summary>
/// <param name="FunctionName">The name of the function being retried</param>
/// <param name="Attempt">The current retry attempt number (1-based)</param>
/// <param name="MaxRetries">Maximum number of retries allowed</param>
/// <param name="Delay">Time to wait before retrying</param>
/// <param name="ExceptionType">The type name of the exception</param>
/// <param name="ErrorMessage">The error message from the exception</param>
[HPD.Agent.Serialization.EventType("FUNCTION_RETRY")]
public record FunctionRetryEvent(
    string FunctionName,
    int Attempt,
    int MaxRetries,
    TimeSpan Delay,
    string ExceptionType,
    string ErrorMessage
) : AgentToolEvent, IObservabilityEvent
{
    public override HPD.Events.EventKind Kind { get; init; } = HPD.Events.EventKind.Diagnostic;

    /// <summary>
    /// The live exception that caused the retry. This value is not serialized and is
    /// therefore <see langword="null"/> after the event is rehydrated.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    internal Exception? Exception { get; init; }

    // Lazy-computed error details
    private ErrorHandling.ProviderErrorDetails? _errorDetails;
    private bool _errorDetailsParsed;

    private ErrorHandling.ProviderErrorDetails? GetErrorDetails()
    {
        if (!_errorDetailsParsed)
        {
            _errorDetailsParsed = true;
            var handler = new ErrorHandling.GenericErrorHandler();
            _errorDetails = handler.ParseError(Exception ?? new Exception(ErrorMessage));
        }
        return _errorDetails;
    }

    /// <summary>
    /// Error category lazily computed from the live exception or persisted error message.
    /// </summary>
    [JsonIgnore]
    public ErrorHandling.ErrorCategory? Category => GetErrorDetails()?.Category;

    /// <summary>
    /// Whether this is a model not found error.
    /// </summary>
    [JsonIgnore]
    public bool IsModelNotFound => Category == ErrorHandling.ErrorCategory.ModelNotFound;

    /// <summary>
    /// Whether this error is retryable.
    /// </summary>
    [JsonIgnore]
    public bool IsRetryable => Category is
        ErrorHandling.ErrorCategory.RateLimitRetryable or
        ErrorHandling.ErrorCategory.ServerError or
        ErrorHandling.ErrorCategory.Transient;
}

/// <summary>
/// Emitted when a model call (LLM streaming) is being retried due to an error.
/// Signals to consumers (like UI) that partial content should be discarded.
/// Emitted by RetryMiddleware for observability and progressive streaming support.
/// Error category is lazily computed from the live exception, or from the persisted
/// error message after the event has been rehydrated.
/// </summary>
/// <remarks>
/// <para><b>Progressive Streaming Pattern:</b></para>
/// <para>
/// This event follows the Gemini CLI pattern for handling streaming retries.
/// When consumers receive this event, they should:
/// </para>
/// <list type="bullet">
/// <item>Clear any partial response text displayed to the user</item>
/// <item>Show a retry indicator (optional)</item>
/// <item>Prepare to receive fresh content from the retry attempt</item>
/// </list>
/// <para>
/// Unlike buffered retry where users see nothing until success, this pattern
/// allows users to see partial responses immediately, then a brief retry indicator,
/// followed by the successful response. This provides better UX than a frozen screen.
/// </para>
/// <para><b>Example (UI Handler):</b></para>
/// <code>
/// case ModelCallRetryEvent retry:
///     // Clear partial response buffer
///     responseBuffer.Clear();
///
///     // Optional: Show retry indicator
///     Console.WriteLine($"⟳ Retrying (attempt {retry.Attempt}/{retry.MaxRetries})...");
///     break;
/// </code>
/// </remarks>
/// <param name="Attempt">The current retry attempt number (1-based)</param>
/// <param name="MaxRetries">Maximum number of retries allowed</param>
/// <param name="Delay">Time to wait before retrying</param>
/// <param name="ExceptionType">The type name of the exception</param>
/// <param name="ErrorMessage">The error message from the exception</param>
[HPD.Agent.Serialization.EventType("MODEL_CALL_RETRY")]
public record ModelCallRetryEvent(
    int Attempt,
    int MaxRetries,
    TimeSpan Delay,
    string ExceptionType,
    string ErrorMessage
) : AgentResilienceEvent, IObservabilityEvent
{
    /// <summary>
    /// The live exception that caused the retry. This value is not serialized and is
    /// therefore <see langword="null"/> after the event is rehydrated.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    internal Exception? Exception { get; init; }

    public override EventChannel Channel { get; init; } = EventChannel.Streaming;
    public override HPD.Events.EventKind Kind { get; init; } = HPD.Events.EventKind.Control;

    // Lazy-computed error details
    private ErrorHandling.ProviderErrorDetails? _errorDetails;
    private bool _errorDetailsParsed;

    private ErrorHandling.ProviderErrorDetails? GetErrorDetails()
    {
        if (!_errorDetailsParsed)
        {
            _errorDetailsParsed = true;
            var handler = new ErrorHandling.GenericErrorHandler();
            _errorDetails = handler.ParseError(Exception ?? new Exception(ErrorMessage));
        }
        return _errorDetails;
    }

    /// <summary>
    /// Error category lazily computed from the live exception or persisted error message.
    /// </summary>
    [JsonIgnore]
    public ErrorHandling.ErrorCategory? Category => GetErrorDetails()?.Category;

    /// <summary>
    /// Whether this is a model not found error.
    /// </summary>
    [JsonIgnore]
    public bool IsModelNotFound => Category == ErrorHandling.ErrorCategory.ModelNotFound;

    /// <summary>
    /// Whether this error is retryable according to the error category.
    /// </summary>
    [JsonIgnore]
    public bool IsRetryable => Category is
        ErrorHandling.ErrorCategory.RateLimitRetryable or
        ErrorHandling.ErrorCategory.ServerError or
        ErrorHandling.ErrorCategory.Transient;
}

/// <summary>
/// Emitted when delta sending is activated.
/// </summary>
[HPD.Agent.Serialization.EventType("DELTA_SENDING_ACTIVATED")]
public record DeltaSendingActivatedEvent(
    string AgentName,
    int MessageCountSent,
    DateTimeOffset Timestamp
) : AgentDiagnosticEvent(Timestamp), IObservabilityEvent
{
    public override HPD.Events.EventKind Kind { get; init; } = HPD.Events.EventKind.Diagnostic;
}

#region Plan Lifecycle Events

/// <summary>
/// Type of plan update operation.
/// </summary>
public enum PlanUpdateType
{
    /// <summary>Plan was created with initial goal and steps</summary>
    Created,

    /// <summary>A step's status was updated</summary>
    StepUpdated,

    /// <summary>A new step was added to the plan</summary>
    StepAdded,

    /// <summary>A context note was added</summary>
    NoteAdded,

    /// <summary>The entire plan was marked as complete</summary>
    Completed,

    /// <summary>Full current plan seeded into a new or replaced journal.</summary>
    Snapshot
}

/// <summary>
/// Consolidated plan update event.
/// Emitted whenever a plan is created or modified, containing the full plan state.
/// </summary>
/// <remarks>
/// <para><b>Design Rationale:</b></para>
/// <para>
/// This emits a single event type with full plan state rather than multiple granular events. Benefits:
/// - Simpler for consumers (one event handler)
/// - Always includes complete context (no partial state)
/// - Reduces serialization registrations
/// </para>
/// <para>
/// The UpdateType discriminator allows consumers to react to specific changes while
/// always having access to the complete plan state for UI synchronization.
/// </para>
/// </remarks>
[HPD.Agent.Serialization.DurableEvent(Required = true)]
[HPD.Agent.Serialization.EventType("PLAN_UPDATED")]
public record PlanUpdatedEvent(
    string PlanId,
    PlanUpdateType UpdateType,
    AgentPlanData Plan,
    string? Explanation,
    DateTimeOffset UpdatedAt
) : AgentEvent, IObservabilityEvent
{
    public override HPD.Events.EventKind Kind { get; init; } = HPD.Events.EventKind.Diagnostic;
}

#endregion

/// <summary>
/// Emitted when agent makes a decision.
/// </summary>
[HPD.Agent.Serialization.EventType("AGENT_DECISION")]
public record AgentDecisionEvent(
    string AgentName,
    string DecisionType,
    int Iteration,
    int ConsecutiveFailures,
    int CompletedFunctionsCount
) : AgentTurnEvent, IObservabilityEvent
{
    public override HPD.Events.EventKind Kind { get; init; } = HPD.Events.EventKind.Diagnostic;
}

/// <summary>
/// Emitted when agent completes successfully.
/// </summary>
[HPD.Agent.Serialization.EventType("AGENT_COMPLETION")]
public record AgentCompletionEvent(
    string AgentName,
    int TotalIterations,
    TimeSpan Duration,
    DateTimeOffset Timestamp
) : AgentTurnEvent(Timestamp), IObservabilityEvent
{
    public override HPD.Events.EventKind Kind { get; init; } = HPD.Events.EventKind.Diagnostic;
}

/// <summary>
/// Snapshot of one middleware state entry at a lifecycle phase.
/// </summary>
public sealed record MiddlewareStateEntrySnapshot(
    string Key,
    string Type,
    string PropertyName,
    StateScope Scope,
    bool Persistent,
    int Version,
    JsonElement? Json,
    string? Error,
    bool Redacted
);

/// <summary>
/// Emitted at stable lifecycle phases with the current internal middleware state.
/// Canonical session, thread, and timestamp attribution is inherited from <see cref="AgentEvent"/>.
/// </summary>
[HPD.Agent.Serialization.EventType("MIDDLEWARE_STATE_SNAPSHOT")]
public record MiddlewareStateSnapshotEvent(
    string AgentName,
    int Iteration,
    string Phase,
    string? CallId,
    int? ToolCallIndex,
    int StateCount,
    IReadOnlyList<MiddlewareStateEntrySnapshot> States
) : AgentDiagnosticEvent, IObservabilityEvent
{
    public override HPD.Events.EventKind Kind { get; init; } = HPD.Events.EventKind.Diagnostic;
}

/// <summary>
/// Snapshot of one middleware state entry change detected across a lifecycle phase.
/// </summary>
public sealed record MiddlewareStateChange(
    string Key,
    string Type,
    string PropertyName,
    StateScope Scope,
    bool Persistent,
    int Version,
    string ChangeType,
    JsonElement? Before,
    JsonElement? After,
    string? Error,
    bool Redacted
);

/// <summary>
/// Emitted when middleware state changes across a stable lifecycle phase.
/// Canonical session, thread, and timestamp attribution is inherited from <see cref="AgentEvent"/>.
/// </summary>
[HPD.Agent.Serialization.EventType("MIDDLEWARE_STATE_CHANGED")]
public record MiddlewareStateChangedEvent(
    string AgentName,
    int Iteration,
    string Phase,
    string? CallId,
    int? ToolCallIndex,
    int ChangeCount,
    IReadOnlyList<MiddlewareStateChange> Changes
) : AgentDiagnosticEvent, IObservabilityEvent
{
    public override HPD.Events.EventKind Kind { get; init; } = HPD.Events.EventKind.Diagnostic;
}

/// <summary>
/// Emitted by ToolCollapsingMiddleware at iteration start to report Collapsing state.
/// Tracks how many ToolHarnesses and skills have been expanded.
/// </summary>
[HPD.Agent.Serialization.EventType("COLLAPSING_STATE")]
public record CollapsingStateEvent(
    string AgentName,
    int Iteration,
    int ExpandedToolHarnessesCount,
    int ExpandedSkillsCount,
    DateTimeOffset Timestamp
) : AgentCapabilityEvent(Timestamp), IObservabilityEvent
{
    public override HPD.Events.EventKind Kind { get; init; } = HPD.Events.EventKind.Diagnostic;
}




#endregion

#region Structured Output Events

/// <summary>
/// A structured output result containing a parsed (partial or complete) value.
/// Emitted by RunStructuredAsync&lt;T&gt;().
/// </summary>
/// <typeparam name="T">The output type</typeparam>
/// <param name="Value">The parsed value (partial or complete)</param>
/// <param name="IsPartial">True if this is an intermediate result, false if final</param>
/// <param name="RawJson">The raw JSON string that was parsed</param>
[HPD.Agent.Serialization.EventRegistrationExcluded]
public sealed record StructuredResultEvent<T>(
    T Value,
    bool IsPartial,
    string RawJson
) : AgentEvent where T : class
{
    public override EventChannel Channel { get; init; } = EventChannel.Streaming;
}

/// <summary>
/// Emitted when structured output parsing fails on final validation.
/// Partial parse failures are silently skipped; this is only for final failures.
/// </summary>
/// <param name="RawJson">The JSON that failed to parse</param>
/// <param name="ErrorMessage">Description of the error</param>
/// <param name="ExpectedTypeName">The type we attempted to deserialize to</param>
/// <param name="Exception">The underlying exception (if any)</param>
[HPD.Agent.Serialization.DurableEvent]
[HPD.Agent.Serialization.EventType("STRUCTURED_OUTPUT_ERROR")]
public sealed record StructuredOutputErrorEvent : AgentStructuredOutputEvent, IErrorEvent
{
    /// <summary>Creates a serializable error event without a live exception.</summary>
    [System.Text.Json.Serialization.JsonConstructor]
    public StructuredOutputErrorEvent(
        string RawJson,
        string ErrorMessage,
        string ExpectedTypeName)
        : this(RawJson, ErrorMessage, ExpectedTypeName, Exception: null)
    {
    }

    public StructuredOutputErrorEvent(
        string RawJson,
        string ErrorMessage,
        string ExpectedTypeName,
        Exception? Exception = null)
    {
        this.RawJson = RawJson;
        this.ErrorMessage = ErrorMessage;
        this.ExpectedTypeName = ExpectedTypeName;
        ErrorException = Exception;
    }

    public string RawJson { get; init; }
    public string ErrorMessage { get; init; }
    public string ExpectedTypeName { get; init; }

    [System.Text.Json.Serialization.JsonIgnore]
    internal Exception? ErrorException { get; init; }

    Exception? IErrorEvent.Exception => ErrorException;

    public override HPD.Events.EventKind Kind { get; init; } = HPD.Events.EventKind.Control;
}

#region Structured Output Observability Events

/// <summary>
/// Emitted when structured output processing starts.
/// Provides observability into structured output operations.
/// </summary>
/// <param name="MessageId">Unique identifier for this structured output operation</param>
/// <param name="OutputTypeName">The name of the output type (e.g., "WeatherReport")</param>
/// <param name="OutputMode">The output mode: "native" or "tool"</param>
[HPD.Agent.Serialization.EventType("STRUCTURED_OUTPUT_START")]
public sealed record StructuredOutputStartEvent(
    string MessageId,
    string OutputTypeName,
    string OutputMode
) : AgentStructuredOutputEvent, IObservabilityEvent
{
    public override HPD.Events.EventKind Kind { get; init; } = HPD.Events.EventKind.Diagnostic;
}

/// <summary>
/// Emitted when a partial structured output is successfully parsed.
/// Used for monitoring streaming partial parse performance.
/// </summary>
/// <param name="MessageId">Unique identifier for this structured output operation</param>
/// <param name="OutputTypeName">The name of the output type</param>
/// <param name="ParseAttempt">The number of parse attempts so far</param>
/// <param name="AccumulatedJsonLength">Current length of accumulated JSON</param>
[HPD.Agent.Serialization.EventType("STRUCTURED_OUTPUT_PARTIAL")]
public sealed record StructuredOutputPartialEvent(
    string MessageId,
    string OutputTypeName,
    int ParseAttempt,
    int AccumulatedJsonLength
) : AgentStructuredOutputEvent, IObservabilityEvent
{
    public override HPD.Events.EventKind Kind { get; init; } = HPD.Events.EventKind.Diagnostic;
}

/// <summary>
/// Emitted when structured output processing completes successfully.
/// Provides performance metrics for monitoring.
/// </summary>
/// <param name="MessageId">Unique identifier for this structured output operation</param>
/// <param name="OutputTypeName">The name of the output type</param>
/// <param name="TotalParseAttempts">Total number of partial parse attempts</param>
/// <param name="FinalJsonLength">Length of the final JSON</param>
/// <param name="Duration">Total duration of structured output processing</param>
[HPD.Agent.Serialization.EventType("STRUCTURED_OUTPUT_COMPLETE")]
public sealed record StructuredOutputCompleteEvent(
    string MessageId,
    string OutputTypeName,
    int TotalParseAttempts,
    int FinalJsonLength,
    TimeSpan Duration
) : AgentStructuredOutputEvent, IObservabilityEvent
{
    public override HPD.Events.EventKind Kind { get; init; } = HPD.Events.EventKind.Diagnostic;
}

#endregion

#endregion

/// <summary>
/// Abstraction for request-session event coordination.
/// Enables middlewares to emit events and wait for responses
/// without knowing about Agent internals.
/// </summary>
/// <remarks>
/// <para>
/// This interface decouples middleware from Agent, enabling:
/// - Clean middleware architecture (no agent reference needed)
/// - Easy unit testing (mock the interface)
/// - Future implementations (e.g., distributed event coordination)
/// </para>
/// <para>
/// <b>Threading:</b> All methods must be thread-safe. Multiple middlewares
/// can emit events concurrently.
/// </para>
/// <para>
