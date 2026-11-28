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
public sealed record InputSubmissionDto(
    string Disposition,
    string? ThreadExecutionId = null,
    DateTimeOffset? StartedAt = null,
    ThreadExecutionDto? ActiveExecution = null,
    AgentInputResult? Result = null);

public sealed record ThreadRuntimeStateDto(
    ThreadJournalCursor ObservedCursor,
    ThreadExecutionDto? ActiveExecution,
    IReadOnlyList<PendingAgentRequestDto> PendingRequests);

public sealed record PendingAgentRequestDto(
    AgentEvent Request,
    DateTimeOffset CreatedAt);
