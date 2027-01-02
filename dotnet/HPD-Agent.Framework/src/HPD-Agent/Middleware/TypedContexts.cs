using System.Collections.Immutable;
using HPD.Agent.ClientTools;
using HPD.Agent.Permissions;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Middleware;

//
// TURN LEVEL CONTEXTS
//

/// <summary>Identifies the semantic source that initiated a message turn.</summary>
public enum AgentTurnTriggerSource
{
    /// <summary>User-authored conversational input initiated the turn.</summary>
    UserInput = 0,
    /// <summary>A queued unified operation notification initiated the turn.</summary>
    BackgroundNotification,
    /// <summary>Accepted steering initiated a continuation within the active turn.</summary>
    SteeringContinuation,
    /// <summary>Framework runtime context initiated the turn.</summary>
    RuntimeContext,
    /// <summary>The existing thread resumed without new input messages.</summary>
    Resume
}

/// <summary>Context for the before-message-turn hook.</summary>
public sealed class BeforeMessageTurnContext : HookContext
{
    /// <summary>The exact semantic input that owns this message turn.</summary>
    public AgentInputEvent? SourceInput => Base.SourceInput;

    private readonly List<ChatMessage> _runtimeContextMessages;

    /// <summary>Gets the semantic source that initiated this turn.</summary>
    public AgentTurnTriggerSource TriggerSource { get; }

    /// <summary>Gets the owned mutable user-input messages for this turn.</summary>
    public IList<ChatMessage> UserInputMessages { get; }

    /// <summary>Gets the runtime-context messages for this turn.</summary>
    public IReadOnlyList<ChatMessage> RuntimeContextMessages => _runtimeContextMessages;

    /// <summary>Gets the active thread's model-visible message history for this turn.</summary>
    public List<ChatMessage> ThreadHistory { get; }

    /// <summary>Gets the agent run options for this turn.</summary>
    public AgentRunConfig RunConfig { get; }
    private protected override AgentRunConfig? CapturedRunConfig => RunConfig;

    /// <summary>Replaces runtime-context content while preserving authoritative notification policy.</summary>
    /// <param name="index">Zero-based runtime-context message index.</param>
    /// <param name="replacement">Policy-preserving replacement message.</param>
    public void ReplaceRuntimeContextMessage(int index, ChatMessage replacement)
    {
        ArgumentNullException.ThrowIfNull(replacement);
        var current = _runtimeContextMessages[index];
        if (replacement.Role != current.Role ||
            replacement.GetSource() != AgentMessageSource.BackgroundNotification ||
            replacement.GetVisibility() != AgentMessageVisibility.Hidden ||
            replacement.GetPersistence() != AgentMessagePersistence.ThreadHistory)
        {
            throw new InvalidOperationException(
                "Runtime notification replacements must keep their role and remain hidden, saved background notifications.");
        }

        if (!string.Equals(current.MessageId, replacement.MessageId, StringComparison.Ordinal))
            throw new InvalidOperationException("Runtime notification replacement must preserve message identity.");

        _runtimeContextMessages[index] = replacement;
    }

    internal BeforeMessageTurnContext(
        AgentContext baseContext,
        IReadOnlyList<ChatMessage> inputMessages,
        List<ChatMessage> conversationHistory,
        AgentRunConfig runConfig)
        : base(baseContext)
    {
        ArgumentNullException.ThrowIfNull(inputMessages);
        var users = inputMessages
            .Where(static message => message.GetSource() == AgentMessageSource.UserInput)
            .ToList();
        _runtimeContextMessages = inputMessages
            .Where(static message => message.GetSource() != AgentMessageSource.UserInput)
            .ToList();
        UserInputMessages = users;
        TriggerSource = inputMessages.Count == 0
            ? AgentTurnTriggerSource.Resume
            : _runtimeContextMessages.Any(static message =>
                message.GetSource() == AgentMessageSource.BackgroundNotification)
                ? AgentTurnTriggerSource.BackgroundNotification
                : users.Count > 0
                    ? AgentTurnTriggerSource.UserInput
                    : AgentTurnTriggerSource.RuntimeContext;
        ThreadHistory = conversationHistory ?? throw new ArgumentNullException(nameof(conversationHistory));
        RunConfig = runConfig ?? throw new ArgumentNullException(nameof(runConfig));
    }
}

/// <summary>
/// Context for AfterMessageTurn hook.
/// Available properties: FinalResponse, TurnHistory, RunConfig, TurnUsage
/// </summary>
public sealed class AfterMessageTurnContext : HookContext
{
    /// <summary>The exact semantic input that owns this message turn.</summary>
    public AgentInputEvent? SourceInput => Base.SourceInput;

    /// <summary>Gets the semantic source that initiated this completed turn.</summary>
    public AgentTurnTriggerSource TriggerSource { get; }

    /// <summary>Gets the user-authored input messages for this turn.</summary>
    public IReadOnlyList<ChatMessage> UserInputMessages { get; }

    /// <summary>Gets the non-user runtime-context messages for this turn.</summary>
    public IReadOnlyList<ChatMessage> RuntimeContextMessages { get; }

    /// <summary>
    /// Final assistant response for this turn.
    ///   Always available (never NULL)
    /// </summary>
    public ChatResponse FinalResponse { get; }

    /// <summary>
    /// Complete current-turn message history. Persistence is decided per message policy;
    /// runtime-context messages remain model-context-only and are never thread history.
    ///   Always available (never NULL)
    /// MUTABLE - middleware can filter/modify before persistence
    /// </summary>
    public List<ChatMessage> TurnHistory { get; }

    /// <summary>
    /// Original run options for this turn.
    ///   Always available (never NULL)
    /// READ-ONLY - represents the user's original intent for this run.
    /// Use for logging, metrics, and turn-level decisions based on user context.
    /// </summary>
    public AgentRunConfig RunConfig { get; }
    private protected override AgentRunConfig? CapturedRunConfig => RunConfig;

    /// <summary>
    /// Token usage accumulated across all LLM iterations in this turn.
    /// Sums InputTokenCount, OutputTokenCount, CachedInputTokenCount, ReasoningTokenCount, etc.
    /// Null if the provider did not return usage data for any iteration.
    /// For per-iteration breakdown see <see cref="IterationUsage"/>.
    /// </summary>
    public UsageDetails? TurnUsage => State.AccumulatedUsage;

    /// <summary>
    /// Per-iteration token usage, one entry per LLM call in this turn.
    /// Index 0 = first LLM call, index 1 = after first tool round-trip, etc.
    /// Entries are null if the provider did not return usage for that iteration.
    /// </summary>
    public ImmutableList<UsageDetails?> IterationUsage => State.IterationUsage;

    internal AfterMessageTurnContext(
        AgentContext baseContext,
        ChatResponse finalResponse,
        List<ChatMessage> turnHistory,
        AgentRunConfig runConfig,
        AgentTurnTriggerSource triggerSource = AgentTurnTriggerSource.UserInput,
        IReadOnlyList<ChatMessage>? userInputMessages = null,
        IReadOnlyList<ChatMessage>? runtimeContextMessages = null)
        : base(baseContext)
    {
        FinalResponse = finalResponse ?? throw new ArgumentNullException(nameof(finalResponse));
        TurnHistory = turnHistory ?? throw new ArgumentNullException(nameof(turnHistory));
        RunConfig = runConfig ?? throw new ArgumentNullException(nameof(runConfig));
        TriggerSource = triggerSource;
        UserInputMessages = userInputMessages ?? [];
        RuntimeContextMessages = runtimeContextMessages ?? [];
    }
}

//
// ITERATION LEVEL CONTEXTS
//

/// <summary>
/// Context for BeforeIteration hook.
/// Available properties: Iteration, Messages, Options, RunConfig, PreviousIterationsUsage, LatestIterationUsage, PreviousIterationUsage
/// </summary>
public sealed class BeforeIterationContext : HookContext
{
    /// <summary>
    /// Current iteration number (0-based).
    ///   Always available
    /// </summary>
    public int Iteration { get; }

    /// <summary>
    /// Messages to send to the LLM for this iteration: the provider-bound projection of the working history.
    ///   Always available (never NULL)
    /// MUTABLE - add context, filter, or rewrite messages for this iteration's request.
    /// This list is a per-iteration copy of the loop's working history. Edits to it reach this iteration's
    /// provider request only and are NOT carried into later iterations or persisted. To change the working
    /// history that later iterations continue from (for example after compaction), call
    /// <see cref="ReplaceHistory"/>.
    /// </summary>
    public List<ChatMessage> Messages { get; }

    /// <summary>
    /// Replaces the loop's working history with <paramref name="messages"/>. Later iterations of this turn
    /// start from the replacement. The replacement is copied; it does not change <see cref="Messages"/> for
    /// the current iteration (set that too if this iteration's request should use it), and it does not rewrite
    /// the durable thread journal.
    /// </summary>
    /// <param name="messages">The new working history, in order.</param>
    public void ReplaceHistory(IReadOnlyList<ChatMessage> messages)
    {
        ArgumentNullException.ThrowIfNull(messages);
        if (_replaceHistory is null)
            throw new InvalidOperationException("This context is not attached to a running agent loop.");
        _replaceHistory(messages);
    }

    private readonly Action<IReadOnlyList<ChatMessage>>? _replaceHistory;

    /// <summary>
    /// Set when this pass re-runs an iteration whose provider call was rejected as exceeding the model's context
    /// window (059 'Overflow backstop'). Only the compaction middleware reads it.
    /// </summary>
    internal ContextOverflowRecovery? Overflow { get; set; }

    /// <summary>
    /// Chat options for this LLM call.
    ///   Always available (never NULL)
    /// MUTABLE - modify tools, instructions, temperature
    /// </summary>
    public ChatOptions Options { get; }

    /// <summary>
    /// Original run options for this turn.
    ///   Always available (never NULL)
    /// READ-ONLY - represents the user's original intent for this run.
    /// Use for iteration-specific decisions based on user preferences and context.
    /// Examples: Adapt temperature, filter tools, or access context properties for tenant/user info.
    /// </summary>
    public AgentRunConfig RunConfig { get; }
    private protected override AgentRunConfig? CapturedRunConfig => RunConfig;

    //
    // CONTROL SIGNALS
    //

    /// <summary>
    /// Set to true to skip the LLM call.
    /// When skipping, populate OverrideResponse with the cached/computed response.
    /// </summary>
    public bool SkipLLMCall { get; set; }

    /// <summary>
    /// When SkipLLMCall is true, this provides the response to use instead.
    /// </summary>
    public ChatMessage? OverrideResponse { get; set; }

    //
    // HELPERS
    //

    /// <summary>
    /// True if this is the first iteration (before any tool calls).
    /// </summary>
    public bool IsFirstIteration => Iteration == 0;

    /// <summary>
    /// The turn's cost total: usage summed across all previous iterations. Every model call's input already
    /// contains the whole context, so this sum counts the context once per iteration and is NOT the size of the
    /// conversation. Use it for cost-aware decisions only. To decide on context size, use
    /// <see cref="LatestIterationUsage"/> or the anchored context measurement (<c>ContextMeasurer</c>).
    /// Null on the first iteration (no previous LLM calls yet).
    /// </summary>
    public UsageDetails? PreviousIterationsUsage => State.AccumulatedUsage;

    /// <summary>
    /// Usage of the most recent iteration that reported any: its <c>InputTokenCount</c> is the provider-reported
    /// size of that call's whole request. Null on the first iteration or when no earlier iteration reported usage.
    /// </summary>
    public UsageDetails? LatestIterationUsage
    {
        get
        {
            var usage = State.IterationUsage;
            for (var i = usage.Count - 1; i >= 0; i--)
                if (usage[i] is { } latest)
                    return latest;
            return null;
        }
    }

    /// <summary>
    /// Per-iteration token usage for all completed iterations so far.
    /// Empty on the first iteration. Indices align with iteration numbers.
    /// </summary>
    public ImmutableList<UsageDetails?> PreviousIterationUsage => State.IterationUsage;

    internal BeforeIterationContext(
        AgentContext baseContext,
        int iteration,
        List<ChatMessage> messages,
        ChatOptions options,
        AgentRunConfig runConfig,
        Action<IReadOnlyList<ChatMessage>>? replaceHistory = null)
        : base(baseContext)
    {
        _replaceHistory = replaceHistory;
        Iteration = iteration;
        Messages = messages ?? throw new ArgumentNullException(nameof(messages));
        Options = options ?? throw new ArgumentNullException(nameof(options));
        RunConfig = runConfig ?? throw new ArgumentNullException(nameof(runConfig));
    }
}

/// <summary>
/// The state of one overflow recovery: the context-window failure the provider reported for an iteration's model
/// call, and whether a middleware made room for a single retry (059 'Overflow backstop').
/// </summary>
internal sealed class ContextOverflowRecovery(Exception failure)
{
    /// <summary>The provider's original failure, surfaced unchanged when nothing could be recovered.</summary>
    public Exception Failure { get; } = failure;

    /// <summary>True once compaction replaced the history, so the iteration's call can be retried.</summary>
    public bool Recovered { get; private set; }

    /// <summary>Records that the history was reduced and the call may be retried.</summary>
    public void MarkRecovered() => Recovered = true;
}

/// <summary>
/// Context for BeforeToolExecution hook.
/// Available properties: Response, ToolCalls, RunConfig
/// </summary>
public sealed class BeforeToolExecutionContext : HookContext
{
    /// <summary>
    /// LLM response for this iteration.
    ///   Always available (never NULL)
    /// </summary>
    public ChatMessage Response { get; }

    /// <summary>
    /// Tool calls requested by LLM in this iteration.
    ///   Always available (never NULL, but may be empty)
    /// </summary>
    public IReadOnlyList<FunctionCallContent> ToolCalls { get; }

    /// <summary>
    /// Original run options for this turn.
    ///   Always available (never NULL)
    /// READ-ONLY - represents the user's original intent for this run.
    /// Use for permission checks, disabled tool mode, and tool-level validation.
    /// </summary>
    public AgentRunConfig RunConfig { get; }
    private protected override AgentRunConfig? CapturedRunConfig => RunConfig;

    //
    // CONTROL SIGNALS
    //

    /// <summary>
    /// Set to true to skip ALL pending tool executions.
    /// When skipping, set OverrideResponse with an appropriate message.
    /// </summary>
    public bool SkipToolExecution { get; set; }

    /// <summary>
    /// When SkipToolExecution is true, this provides the response to use instead.
    /// </summary>
    public ChatMessage? OverrideResponse { get; set; }

    internal BeforeToolExecutionContext(
        AgentContext baseContext,
        ChatMessage response,
        IReadOnlyList<FunctionCallContent> toolCalls,
        AgentRunConfig runConfig)
        : base(baseContext)
    {
        Response = response ?? throw new ArgumentNullException(nameof(response));
        ToolCalls = toolCalls ?? throw new ArgumentNullException(nameof(toolCalls));
        RunConfig = runConfig ?? throw new ArgumentNullException(nameof(runConfig));
    }
}

/// <summary>
/// Context for AfterIteration hook.
/// Available properties: Iteration, ToolResults, ToolOutcomes, RunConfig
/// </summary>
public sealed class AfterIterationContext : HookContext
{
    /// <summary>
    /// Current iteration number (0-based).
    ///   Always available
    /// </summary>
    public int Iteration { get; }

    /// <summary>
    /// Results from tool execution.
    ///   Always available (never NULL, but may be empty)
    /// </summary>
    public IReadOnlyList<FunctionResultContent> ToolResults { get; }

    /// <summary>
    /// Typed outcome of each call in <see cref="ToolResults"/>, keyed by call ID.
    /// Use this, not result text or <see cref="FunctionResultContent.Exception"/>, to judge how a call ended.
    /// </summary>
    public IReadOnlyDictionary<string, FunctionCallOutcome> ToolOutcomes { get; }

    /// <summary>
    /// Original run options for this turn.
    ///   Always available (never NULL)
    /// READ-ONLY - represents the user's original intent for this run.
    /// Use for error tracking, metrics collection, and iteration-level logging with user context.
    /// </summary>
    public AgentRunConfig RunConfig { get; }
    private protected override AgentRunConfig? CapturedRunConfig => RunConfig;

    //
    // HELPERS
    //

    /// <summary>
    /// True if every call's disposition is a success (see <see cref="FunctionInvocationDispositionExtensions.IsSuccess"/>).
    /// </summary>
    public bool AllToolsSucceeded => ToolOutcomes.Values.All(static outcome => outcome.Outcome.IsSuccess);

    /// <summary>
    /// True if any call's disposition is an error (see <see cref="FunctionInvocationDispositionExtensions.IsError"/>).
    /// </summary>
    public bool AnyToolFailed => ToolOutcomes.Values.Any(static outcome => outcome.Outcome.IsError);

    /// <summary>Gets the typed outcome of the call with <paramref name="callId"/>, or null when it is not in this iteration.</summary>
    public FunctionCallOutcome? GetOutcome(string callId) =>
        ToolOutcomes.TryGetValue(callId, out var outcome) ? outcome : null;

    internal AfterIterationContext(
        AgentContext baseContext,
        int iteration,
        IReadOnlyList<FunctionResultContent> toolResults,
        IReadOnlyDictionary<string, FunctionCallOutcome> toolOutcomes,
        AgentRunConfig runConfig)
        : base(baseContext)
    {
        Iteration = iteration;
        ToolResults = toolResults ?? throw new ArgumentNullException(nameof(toolResults));
        ToolOutcomes = toolOutcomes ?? throw new ArgumentNullException(nameof(toolOutcomes));
        RunConfig = runConfig ?? throw new ArgumentNullException(nameof(runConfig));
    }
}

//
// FUNCTION LEVEL CONTEXTS
//

/// <summary>
/// Context for BeforeFunction hook.
/// Available properties: Function, CallId, Arguments, ToolHarnessName, SkillName, RunConfig
/// </summary>
public sealed class BeforeFunctionContext : HookContext
{
    /// <summary>Gets the canonical function and binding resolved before middleware.</summary>
    internal ResolvedFunction? ResolvedFunction { get; set; }

    /// <summary>What decides when the function asks for permission while it runs.</summary>
    internal PermissionDecider? Decider { get; set; }

    /// <summary>Gets the invocation-bound grant issued during permission admission.</summary>
    public FunctionPermissionGrant? PermissionGrant { get; internal set; }
    /// <summary>Gets whether the fully resolved builder/run/action/function policy requires permission.</summary>
    public bool PermissionRequired { get; internal set; }
    /// <summary>Gets the immutable action and invocation-mode facts resolved before this hook.</summary>
    public ResolvedFunctionInvocation? InvocationMode { get; }
    /// <summary>
    /// The function being invoked.
    ///   Can be NULL when LLM calls an unknown/unavailable function (unless TerminateOnUnknownCalls is enabled)
    /// </summary>
    public AIFunction? Function { get; }

    /// <summary>
    /// Unique call ID for this function invocation.
    ///   Always available (never NULL)
    /// </summary>
    public string CallId { get; }

    /// <summary>
    /// Runtime-assigned invocation metadata for this tool call, if it belongs to a batch.
    /// </summary>
    public ToolInvocationInfo? Invocation { get; }

    /// <summary>
    /// Model order of this tool call within its batch, if available.
    /// </summary>
    public int? ToolCallIndex => Invocation?.ToolCallIndex;

    /// <summary>
    /// Read-only view of the invocation group this call is admitted in: stable group id, kind, the ordered
    /// sibling calls (function, arguments, resolved invocation, call id), this call's position, and the parent
    /// plan invocation when there is one. A single call is a group of one.
    /// </summary>
    public InvocationGroupView Group { get; private set; }

    internal void SetGroup(InvocationGroupView group) =>
        Group = group ?? throw new ArgumentNullException(nameof(group));

    /// <summary>
    /// Arguments passed to this function call.
    ///   Always available (never NULL, but may be empty)
    /// </summary>
    public IReadOnlyDictionary<string, object?> Arguments { get; }

    /// <summary>
    /// Name of the ToolHarness that contains this function, if any.
    /// May be NULL if function is not part of a ToolHarness.
    /// </summary>
    public string? ToolHarnessName { get; }

    /// <summary>
    /// Name of the skill that referenced this function, if any.
    /// May be NULL if function is not part of a skill.
    /// </summary>
    public string? SkillName { get; }

    /// <summary>
    /// Original run options for this turn.
    ///   Always available (never NULL)
    /// READ-ONLY - represents the user's original intent for this run.
    /// Use for permission validation, disabled tool mode, and function-level authorization.
    /// </summary>
    public AgentRunConfig RunConfig { get; }
    private protected override AgentRunConfig? CapturedRunConfig => RunConfig;

    /// <summary>
    /// Runtime-owned background task registry available to function interception middleware.
    /// May be null when the function is not running inside an agent runtime.
    /// </summary>
    /// <summary>
    /// Runtime-owned registry for client-owned background tool operations.
    /// May be null when the function is not running inside an agent runtime.
    /// </summary>
    public IClientToolOperationRegistry? ClientToolOperations { get; }

    //
    // CONTROL SIGNALS
    //

    /// <summary>True once a middleware called <see cref="Block"/>: the body will not run.</summary>
    public bool IsBlocked => BlockOutcome is not null;

    /// <summary>The outcome recorded by <see cref="Block"/>, or null when the call is not blocked.</summary>
    public FunctionInvocationOutcome? BlockOutcome { get; private set; }

    /// <summary>The model-facing result recorded by <see cref="Block"/>.</summary>
    public object? BlockResult { get; private set; }

    /// <summary>The body settlement recorded by <see cref="Block"/>.</summary>
    public FunctionBodySettlement BlockSettlement { get; private set; }

    /// <summary>
    /// The model-facing result for a call whose target is unknown (<see cref="Function"/> is null), set with
    /// <see cref="SetUnknownTargetResult"/>. Null uses the framework's "not found" message.
    /// </summary>
    public object? UnknownTargetResult { get; private set; }

    /// <summary>The reason code set with <see cref="SetUnknownTargetResult"/>.</summary>
    public string? UnknownTargetReasonCode { get; private set; }

    /// <summary>
    /// Blocks THIS call: its body will not run, and the call ends with <paramref name="outcome"/> and
    /// <paramref name="result"/> as the model-facing result. A later middleware that blocks replaces both.
    /// </summary>
    /// <param name="outcome">How the call ended. <see cref="FunctionInvocationDisposition.OutputToolTerminated"/> is owned by the framework.</param>
    /// <param name="result">The result the model receives.</param>
    /// <param name="settlement">
    /// Whether work done on the call's behalf elsewhere is known to have stopped. The default, <see cref="FunctionBodySettlement.NotStarted"/>,
    /// fits a call nothing ran for; a middleware that delegated the call (for example to a client) reports what it knows.
    /// </param>
    public void Block(
        FunctionInvocationOutcome outcome,
        object? result,
        FunctionBodySettlement settlement = FunctionBodySettlement.NotStarted)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        if (outcome.Disposition == FunctionInvocationDisposition.OutputToolTerminated)
            throw new ArgumentException("Output-tool termination is decided by the framework, not by middleware.", nameof(outcome));
        BlockOutcome = outcome;
        BlockResult = result;
        BlockSettlement = settlement;
    }

    /// <summary>
    /// Replaces the model-facing result of a call to an unknown target without blocking it. The call still ends
    /// <see cref="FunctionInvocationDisposition.UnknownTarget"/>, and completion hooks still run.
    /// </summary>
    /// <param name="result">The result the model receives instead of the "not found" message.</param>
    /// <param name="reasonCode">An optional reason code for the outcome, for example <c>collapsed_target_recovered</c>.</param>
    /// <exception cref="InvalidOperationException">The call's target is known.</exception>
    public void SetUnknownTargetResult(object? result, string? reasonCode = null)
    {
        if (Function is not null)
            throw new InvalidOperationException("Only a call to an unknown target can have an unknown-target result.");
        UnknownTargetResult = result;
        UnknownTargetReasonCode = reasonCode;
    }

    //
    // HELPERS
    //

    /// <summary>
    /// True if this function is part of a skill.
    /// </summary>
    public bool IsSkillFunction => SkillName != null;

    /// <summary>
    /// True if this function is part of a ToolHarness.
    /// </summary>
    public bool IsToolHarnessFunction => ToolHarnessName != null;

    internal BeforeFunctionContext(
        AgentContext baseContext,
        AIFunction? function,
        string callId,
        IReadOnlyDictionary<string, object?> arguments,
        string? toolharnessName,
        string? skillName,
        AgentRunConfig runConfig,
        ToolInvocationInfo? invocation = null,
        IClientToolOperationRegistry? clientToolOperations = null,
        ResolvedFunctionInvocation? invocationMode = null)
        : base(baseContext)
    {
        Function = function; // Can be null for unknown functions
        CallId = callId ?? throw new ArgumentNullException(nameof(callId));
        Invocation = invocation;
        Arguments = arguments ?? throw new ArgumentNullException(nameof(arguments));
        ToolHarnessName = toolharnessName;
        SkillName = skillName;
        RunConfig = runConfig ?? throw new ArgumentNullException(nameof(runConfig));
        InvocationMode = invocationMode;
        ClientToolOperations = clientToolOperations;
        // A context created outside a coordinator group is a group of one; the coordinator replaces this view.
        var identity = new InvocationIdentity(
            Guid.NewGuid().ToString("N"), baseContext.ThreadExecutionId ?? string.Empty, null, callId,
            Guid.NewGuid().ToString("N"), 0);
        Group = new InvocationGroupView(
            identity.GroupId,
            InvocationGroupKind.Single,
            [new InvocationGroupCall(identity, callId, function?.Name, function, arguments, invocationMode)],
            0,
            null);
    }
}

/// <summary>
/// Context for AfterFunction hook.
/// Available properties: Function, CallId, Result, Exception, ToolHarnessName, SkillName, RunConfig
/// </summary>
public sealed class AfterFunctionContext : HookContext
{
    /// <summary>Gets the immutable action and invocation-mode facts for the completed call.</summary>
    public ResolvedFunctionInvocation? InvocationMode { get; }

    /// <summary>Gets an operation committed by a ToolBody call before completion or failure.</summary>
    public CommittedToolBodyOperation? CommittedToolBodyOperation { get; private set; }

    internal void SetCommittedToolBodyOperation(CommittedToolBodyOperation? operation) =>
        CommittedToolBodyOperation = operation;

    /// <summary>Identity of this invocation: the same identity <see cref="BeforeFunctionContext"/> admission saw.</summary>
    public InvocationIdentity InvocationIdentity { get; private set; }

    /// <summary>
    /// Read-only view of the group this call was released in, positioned at this call (the same view
    /// <see cref="BeforeFunctionContext.Group"/> carries). A single call is a group of one.
    /// </summary>
    public InvocationGroupView Group { get; private set; }

    internal void SetInvocation(InvocationIdentity identity, InvocationGroupView group)
    {
        InvocationIdentity = identity ?? throw new ArgumentNullException(nameof(identity));
        Group = group ?? throw new ArgumentNullException(nameof(group));
    }

    /// <summary>
    /// The function that was invoked.
    ///   Can be NULL when an unknown function was called
    /// </summary>
    public AIFunction? Function { get; }

    /// <summary>
    /// Unique call ID for this function invocation.
    ///   Always available (never NULL)
    /// </summary>
    public string CallId { get; }

    /// <summary>
    /// Runtime-assigned invocation metadata for this tool call, if it belongs to a batch.
    /// </summary>
    public ToolInvocationInfo? Invocation { get; }

    /// <summary>
    /// Model order of this tool call within its batch, if available.
    /// </summary>
    public int? ToolCallIndex => Invocation?.ToolCallIndex;

    /// <summary>
    /// Original result returned by the function body before AfterFunction middleware transformations.
    /// </summary>
    public object? OriginalResult { get; }

    /// <summary>
    /// Result of the function execution as it will be sent back to the model.
    /// NULL if function threw an exception.
    /// MUTABLE - middleware can transform the model-facing result.
    /// </summary>
    public object? Result { get; set; }

    /// <summary>
    /// Per-call structured metadata recorded by the function body or wrapping middleware.
    /// This is not the function result and is intended for state commits, events, and diagnostics.
    /// </summary>
    public ToolResultMetadata ResultMetadata { get; }

    /// <summary>
    /// Exception from function execution (if failed).
    /// NULL if function succeeded.
    /// MUTABLE - middleware can transform/wrap exceptions. Changing it does not change <see cref="Outcome"/>.
    /// </summary>
    public Exception? Exception { get; set; }

    /// <summary>
    /// How the call ended, as decided by the framework. Completion hooks change it only through <see cref="SetOutcome"/>;
    /// editing <see cref="Result"/> or <see cref="Exception"/> does not change it.
    /// </summary>
    public FunctionInvocationOutcome Outcome { get; private set; }

    /// <summary>The outcome the framework decided before any completion hook ran.</summary>
    public FunctionInvocationOutcome OriginalOutcome { get; }

    /// <summary>Whether the call's body is known to have stopped. Hooks cannot change it.</summary>
    public FunctionBodySettlement Settlement { get; }

    /// <summary>True once a completion hook changed the outcome through <see cref="SetOutcome"/>.</summary>
    public bool OutcomeChanged => !ReferenceEquals(Outcome, OriginalOutcome);

    /// <summary>
    /// Changes how this call ended, for example to report a domain failure the body returned as a value.
    /// </summary>
    /// <param name="outcome">The new outcome. <see cref="FunctionInvocationDisposition.OutputToolTerminated"/> is owned by the framework.</param>
    public void SetOutcome(FunctionInvocationOutcome outcome)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        if (outcome.Disposition == FunctionInvocationDisposition.OutputToolTerminated)
            throw new ArgumentException("Output-tool termination is decided by the framework, not by middleware.", nameof(outcome));
        Outcome = outcome;
    }

    /// <summary>
    /// Name of the ToolHarness that contains this function, if any.
    /// May be NULL if function is not part of a ToolHarness.
    /// </summary>
    public string? ToolHarnessName { get; }

    /// <summary>
    /// Name of the skill that referenced this function, if any.
    /// May be NULL if function is not part of a skill.
    /// </summary>
    public string? SkillName { get; }

    /// <summary>
    /// Original run options for this turn.
    ///   Always available (never NULL)
    /// READ-ONLY - represents the user's original intent for this run.
    /// Use for audit logging, metrics, and result transformation based on user context.
    /// </summary>
    public AgentRunConfig RunConfig { get; }
    private protected override AgentRunConfig? CapturedRunConfig => RunConfig;

    //
    // HELPERS
    //

    /// <summary>
    /// True if <see cref="Outcome"/> is a success disposition.
    /// </summary>
    public bool IsSuccess => Outcome.IsSuccess;

    /// <summary>
    /// True if <see cref="Outcome"/> is not a success disposition.
    /// </summary>
    public bool IsFailure => !IsSuccess;

    /// <summary>
    /// True if this function is part of a skill.
    /// </summary>
    public bool IsSkillFunction => SkillName != null;

    /// <summary>
    /// True if this function is part of a ToolHarness.
    /// </summary>
    public bool IsToolHarnessFunction => ToolHarnessName != null;

    internal AfterFunctionContext(
        AgentContext baseContext,
        AIFunction? function,
        string callId,
        object? result,
        Exception? exception,
        AgentRunConfig runConfig,
        string? toolharnessName,
        string? skillName,
        ToolInvocationInfo? invocation,
        ToolResultMetadata? resultMetadata,
        ResolvedFunctionInvocation? invocationMode,
        FunctionInvocationOutcome outcome,
        FunctionBodySettlement settlement)
        : base(baseContext)
    {
        Function = function; // Can be null for unknown functions
        CallId = callId ?? throw new ArgumentNullException(nameof(callId));
        Invocation = invocation;
        OriginalResult = result;
        Result = result;
        Exception = exception;
        OriginalOutcome = outcome ?? throw new ArgumentNullException(nameof(outcome));
        Outcome = outcome;
        Settlement = settlement;
        ResultMetadata = resultMetadata ?? new ToolResultMetadata();
        ToolHarnessName = toolharnessName;
        SkillName = skillName;
        RunConfig = runConfig ?? throw new ArgumentNullException(nameof(runConfig));
        InvocationMode = invocationMode;
        // A context created outside a coordinator group is a group of one; the coordinator replaces this view.
        InvocationIdentity = new InvocationIdentity(
            Guid.NewGuid().ToString("N"), baseContext.ThreadExecutionId ?? string.Empty, null, callId,
            Guid.NewGuid().ToString("N"), 0);
        Group = new InvocationGroupView(
            InvocationIdentity.GroupId,
            InvocationGroupKind.Single,
            [new InvocationGroupCall(InvocationIdentity, callId, function?.Name, function,
                new Dictionary<string, object?>(), invocationMode)],
            0,
            null);
    }
}

//
// THREAD LIFECYCLE CONTEXTS
//

/// <summary>
/// Context for the BeforeThreadForkCommit hook.
/// Available properties: SourceThread, TargetThread, ForkedAtMessageIndex, ForkedAtMessageId, ForkOptions.
/// </summary>
public sealed class BeforeThreadForkCommitContext : HookContext
{
    /// <summary>
    /// Thread being forked from.
    /// </summary>
    public Thread SourceThread { get; }

    /// <summary>
    /// New thread being created. This thread has not been persisted yet.
    /// </summary>
    public Thread TargetThread { get; }

    /// <summary>
    /// Resolved source message index where the fork occurs. The fork includes this message.
    /// Null means the fork starts from the root before any source messages.
    /// </summary>
    public int? ForkedAtMessageIndex { get; }

    /// <summary>
    /// Stable id of the source message at the fork point, if available.
    /// </summary>
    public string? ForkedAtMessageId { get; }

    /// <summary>
    /// Typed options used to create the fork.
    /// </summary>
    public ThreadForkOptions ForkOptions { get; }

    /// <summary>
    /// Historical non-structural event fragment produced by middleware. Framework-owned
    /// target identity, topology, registry, grants, and operation facts cannot be replaced.
    /// </summary>
    public IReadOnlyList<AgentEvent>? HistoricalEvents { get; set; }

    internal BeforeThreadForkCommitContext(
        AgentContext baseContext,
        Thread sourceThread,
        Thread targetThread,
        int? forkedAtMessageIndex,
        string? forkedAtMessageId,
        ThreadForkOptions? forkOptions = null)
        : base(baseContext)
    {
        SourceThread = sourceThread ?? throw new ArgumentNullException(nameof(sourceThread));
        TargetThread = targetThread ?? throw new ArgumentNullException(nameof(targetThread));
        ForkedAtMessageIndex = forkedAtMessageIndex;
        ForkedAtMessageId = forkedAtMessageId;
        ForkOptions = forkOptions ?? ThreadForkOptions.Default;
    }
}

//
// HELPER TYPES
//

/// <summary>
/// Runtime-assigned metadata for a model-emitted tool/function invocation.
/// </summary>
public sealed record ToolInvocationInfo(
    string CallId,
    string? FunctionName,
    int ToolCallIndex);

/// <summary>
/// Mutable, per-call metadata side channel for function results.
/// </summary>
public sealed class ToolResultMetadata
{
    private readonly Dictionary<string, object?> _values = new(StringComparer.Ordinal);

    public IReadOnlyDictionary<string, object?> Values => _values;

    public void Set<T>(string key, T value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        _values[key] = value;
    }

    public bool TryGet<T>(string key, out T value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        if (_values.TryGetValue(key, out var raw) && raw is T typed)
        {
            value = typed;
            return true;
        }

        value = default!;
        return false;
    }
}
