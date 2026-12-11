using System.Text.Json;
using System.Text.Json.Serialization;

namespace HPD.Agent;

/// <summary>
/// Represents the completed result of an agent turn.
/// </summary>
public sealed record AgentTurnResult
{
    /// <summary>
    /// Gets an empty result with no thread: an input abandoned because its agent shut down. Every other result says
    /// which thread it is for.
    /// </summary>
    public static AgentTurnResult Empty { get; } = new();

    /// <summary>Returns an empty result for an input on <paramref name="thread"/> that completed without a turn.</summary>
    public static AgentTurnResult EmptyOn(ThreadKey thread) => new() { Thread = thread };

    /// <summary>An empty result on the input's thread, or <see cref="Empty"/> when the input names no thread.</summary>
    internal static AgentTurnResult EmptyFor(AgentInputEvent input) =>
        input.SessionId is { Length: > 0 } sessionId && input.ThreadId is { Length: > 0 } threadId
            ? EmptyOn(new ThreadKey(sessionId, threadId))
            : Empty;

    /// <summary>
    /// Gets the thread the turn ran on. A run without a session reports the session and first thread it created.
    /// Null only for <see cref="Empty"/>. Results from <see cref="AgentRuntime.RunAsync(string, string?, string?, string?, AgentRunConfig?, IReadOnlyList{SubAgentRunConfig}?, CancellationToken)"/>
    /// and <see cref="ThreadHandle"/> always have one.
    /// </summary>
    public ThreadKey? Thread { get; init; }

    /// <summary>
    /// Gets the concatenated assistant text emitted by the turn.
    /// </summary>
    public string Text { get; init; } = string.Empty;

    /// <summary>
    /// Gets the events emitted by the turn.
    /// </summary>
    public IReadOnlyList<AgentEvent> Events { get; init; } = Array.Empty<AgentEvent>();

    /// <summary>
    /// Gets the tool calls completed during the turn.
    /// </summary>
    public IReadOnlyList<AgentToolCallResult> ToolCalls { get; init; } = Array.Empty<AgentToolCallResult>();

    /// <summary>
    /// Gets the turn start event, when available.
    /// </summary>
    public MessageTurnStartedEvent? Started { get; init; }

    /// <summary>
    /// Gets the turn completion event, when available.
    /// </summary>
    public MessageTurnFinishedEvent? Finished { get; init; }

    /// <summary>
    /// Gets the heterogeneous usage summary for every provider operation in the message turn.
    /// </summary>
    public MessageTurnUsageSummary? Usage => Finished?.Usage;

    /// <summary>
    /// Gets the duration reported by the completed turn, when available.
    /// </summary>
    public TimeSpan? Duration => Finished?.Duration;
}

/// <summary>Describes how a semantic agent input was admitted or completed. Serialized by its snake_case name.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<AgentInputDisposition>))]
public enum AgentInputDisposition
{
    /// <summary>The input ran to completion.</summary>
    [JsonStringEnumMemberName("completed")] Completed,
    /// <summary>The input started an execution.</summary>
    [JsonStringEnumMemberName("started")] Started,
    /// <summary>The active execution accepted the control input.</summary>
    [JsonStringEnumMemberName("accepted")] Accepted,
    /// <summary>No runtime input is currently active.</summary>
    [JsonStringEnumMemberName("no_active_execution")] NoActiveExecution,
    /// <summary>The requested execution does not match the active execution.</summary>
    [JsonStringEnumMemberName("active_execution_mismatch")] ActiveExecutionMismatch,
    /// <summary>The active input cannot accept the requested control.</summary>
    [JsonStringEnumMemberName("active_input_not_steerable")] ActiveInputNotSteerable,
    /// <summary>The active execution has closed control-input acceptance.</summary>
    [JsonStringEnumMemberName("execution_finishing")] ExecutionFinishing,
    /// <summary>The input waits behind an execution it cannot join, and starts after it.</summary>
    [JsonStringEnumMemberName("queued")] Queued
}

/// <summary>Represents the result of submitting a semantic <see cref="AgentInputEvent"/>.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "type")]
[JsonDerivedType(typeof(AgentInputResult.Completed), "completed")]
[JsonDerivedType(typeof(AgentInputResult.NotRun), "notRun")]
[JsonDerivedType(typeof(AgentInputResult.Control), "control")]
[JsonDerivedType(typeof(AgentInputResult.Responded), "responded")]
public abstract record AgentInputResult
{
    private AgentInputResult() { }

    /// <summary>One distinct work item reached terminal completion.</summary>
    public sealed record Completed(
        AgentTurnResult TurnResult,
        string? ThreadExecutionId) : AgentInputResult;

    /// <summary>
    /// The input ended at admission without a turn of its own: it joined the running turn
    /// (<see cref="AgentAdmission.Joined"/>), was rejected (<see cref="AgentAdmission.Rejected"/>), or repeated an input
    /// the session already received (<see cref="AgentAdmission.Duplicate"/>).
    /// </summary>
    public sealed record NotRun(AgentAdmission Admission) : AgentInputResult;

    /// <summary>An immediate control was accepted or an expected race was rejected.</summary>
    public sealed record Control(
        AgentInputDisposition Disposition,
        string? ThreadExecutionId) : AgentInputResult;

    /// <summary>The outcome of a <see cref="RespondInputEvent"/>.</summary>
    public sealed record Responded(AgentRespondResult Result) : AgentInputResult;
}

/// <summary>Internal receipt for one tracked runtime submission.</summary>
internal sealed record RuntimeInputReceipt(
    AgentInputEvent Input,
    Task<AgentRuntimeInputOutcome> Completion,
    CancellationToken CallerToken,
    CancellationTokenRegistration CancellationRegistration) : IDisposable
{
    public void Dispose() => CancellationRegistration.Dispose();
}

/// <summary>
/// Execution outcome reported by the runtime queue. Hosted lifecycle controllers use this
/// result to commit their terminal thread-run fact; the core runtime does not create one.
/// </summary>
public sealed record AgentRuntimeInputOutcome(
    AgentInputResult Result,
    bool Cancelled,
    Exception? Error);

/// <summary>
/// Represents one tool call observed during an agent turn.
/// </summary>
public sealed record AgentToolCallResult
{
    /// <summary>
    /// Gets the provider call identifier.
    /// </summary>
    public string CallId { get; init; } = string.Empty;

    /// <summary>
    /// Gets the tool name requested by the model.
    /// </summary>
    public string Name { get; init; } = string.Empty;

    /// <summary>
    /// Gets the tool call argument JSON, when available.
    /// </summary>
    public string? ArgumentsJson { get; init; }

    /// <summary>
    /// Gets the tool result payload, when available.
    /// </summary>
    public ToolResultPayload? Result { get; init; }

    /// <summary>
    /// Gets a display-ready tool result text, when available.
    /// </summary>
    public string? Text => NormalizeResultText(Result?.Text);

    /// <summary>
    /// Gets the parent toolharness name, when available.
    /// </summary>
    public string? ToolHarnessName { get; init; }

    /// <summary>
    /// Gets the capability type behind the tool call, when available.
    /// </summary>
    public ToolCallType? CallType { get; init; }

    private static string? NormalizeResultText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return text;
        }

        try
        {
            using var document = JsonDocument.Parse(text);
            if (document.RootElement.ValueKind == JsonValueKind.String)
            {
                return document.RootElement.GetString();
            }
        }
        catch (JsonException)
        {
        }

        return text;
    }
}

internal sealed class AgentTurnResultBuilder
{
    private readonly List<AgentEvent> _events = new();
    private readonly List<string> _textMessageOrder = new();
    private readonly Dictionary<string, System.Text.StringBuilder> _textByMessageId = new();
    private readonly HashSet<string> _toolCallMessageIds = new();
    private readonly List<string> _toolCallOrder = new();
    private readonly Dictionary<string, ToolCallStartEvent> _toolCallStarts = new();
    private readonly Dictionary<string, string> _toolCallArgs = new();
    private readonly Dictionary<string, ToolCallResultEvent> _toolCallResults = new();
    private MessageTurnStartedEvent? _started;
    private MessageTurnFinishedEvent? _finished;

    public void Add(AgentEvent evt)
    {
        _events.Add(evt);

        switch (evt)
        {
            case TextDeltaEvent delta:
                if (!_textByMessageId.TryGetValue(delta.MessageId, out var text))
                {
                    text = new System.Text.StringBuilder();
                    _textByMessageId[delta.MessageId] = text;
                    _textMessageOrder.Add(delta.MessageId);
                }

                text.Append(delta.Text);
                break;

            case ToolCallStartEvent toolCall:
                _toolCallMessageIds.Add(toolCall.MessageId);
                if (!_toolCallStarts.ContainsKey(toolCall.CallId))
                {
                    _toolCallOrder.Add(toolCall.CallId);
                }

                _toolCallStarts[toolCall.CallId] = toolCall;
                break;

            case ToolCallArgsEvent args:
                _toolCallArgs[args.CallId] = args.ArgsJson;
                break;

            case ToolCallResultEvent result:
                _toolCallResults[result.CallId] = result;
                break;

            case MessageTurnStartedEvent started:
                _started ??= started;
                break;

            case MessageTurnFinishedEvent finished:
                _finished = finished;
                break;
        }
    }

    public AgentTurnResult Build(ThreadKey? thread = null) => new()
    {
        Thread = thread ?? (_started is { SessionId: { Length: > 0 } sessionId, ThreadId: { Length: > 0 } threadId }
            ? new ThreadKey(sessionId, threadId)
            : null),
        Text = string.Concat(_textMessageOrder
            .Where(messageId => !_toolCallMessageIds.Contains(messageId))
            .Select(messageId => _textByMessageId[messageId].ToString())),
        Events = _events.ToArray(),
        ToolCalls = _toolCallOrder
            .Where(callId => _toolCallStarts.ContainsKey(callId))
            .Select(callId =>
            {
                var start = _toolCallStarts[callId];
                _toolCallArgs.TryGetValue(callId, out var args);
                _toolCallResults.TryGetValue(callId, out var result);

                return new AgentToolCallResult
                {
                    CallId = callId,
                    Name = start.Name,
                    ArgumentsJson = args,
                    Result = result?.Result,
                    ToolHarnessName = result?.ToolHarnessName ?? start.ToolHarnessName,
                    CallType = result?.CallType ?? start.CallType
                };
            })
            .ToArray(),
        Started = _started,
        Finished = _finished
    };
}
