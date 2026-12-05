using HPD.Agent;

namespace HPD.Agent.Hosting.Data;

/// <summary>
/// Normal hosted-runtime text input request.
/// The route supplies the session and thread; <paramref name="AgentId"/> names the agent that runs it.
/// </summary>
/// <param name="Text">The user message.</param>
/// <param name="RunConfig">Per-run configuration.</param>
/// <param name="ClientInputId">Client correlation id for reconciling the admitted message.</param>
/// <param name="AgentId">The agent that runs the input; null runs the runtime's default agent.</param>
public sealed record StreamTextRequest(
    string Text,
    AgentRunConfig? RunConfig = null,
    string? ClientInputId = null,
    string? AgentId = null);

/// <summary>Describes hosted admission of a semantic agent input.</summary>
/// <param name="Disposition">
/// <c>started</c>, <c>steered</c>, <c>queued</c> (waits behind <paramref name="ActiveThreadExecutionId"/> and starts
/// after it; its own execution appears on the thread's event stream), or a control disposition.
/// </param>
/// <param name="ThreadExecutionId">The input's own execution, once it has one.</param>
/// <param name="StartedAt">When the input's execution started.</param>
/// <param name="Result">The result of input that completes within the request.</param>
/// <param name="ActiveThreadExecutionId">For <c>queued</c>: the execution the input waits behind.</param>
public sealed record InputSubmissionDto(
    string Disposition,
    string? ThreadExecutionId = null,
    DateTimeOffset? StartedAt = null,
    AgentInputResult? Result = null,
    string? ActiveThreadExecutionId = null);

public sealed record ThreadRuntimeStateDto(
    ThreadJournalCursor ObservedCursor,
    ThreadExecutionDto? ActiveExecution,
    IReadOnlyList<PendingAgentRequestDto> PendingRequests);

public sealed record PendingAgentRequestDto(
    AgentEvent Request,
    DateTimeOffset CreatedAt);
