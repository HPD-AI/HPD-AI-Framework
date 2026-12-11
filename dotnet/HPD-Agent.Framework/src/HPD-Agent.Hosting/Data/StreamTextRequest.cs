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
/// <param name="Admission">
/// How the input was admitted: <c>started</c>, <c>interrupted</c>, <c>joined</c> (the running turn reads it),
/// <c>queued</c> (it waits behind the active execution and starts after it; its own execution appears on the thread's
/// event stream), <c>rejected</c>, <c>duplicate</c> (the session already received its <c>clientInputId</c>), or
/// <c>noExecution</c> for a control.
/// </param>
/// <param name="Result">For <c>noExecution</c>: the control's result, which completes within the request.</param>
public sealed record InputSubmissionDto(
    AgentAdmission Admission,
    AgentInputResult? Result = null);

/// <summary>A thread's state, read with the requests pending on the threads its reader observes.</summary>
/// <param name="ObservedCursor">The anchor thread's journal head.</param>
/// <param name="ActiveExecution">The execution running on the anchor thread, or null.</param>
/// <param name="PendingRequests">The requests pending on the selected threads, thread by thread, oldest thread first.</param>
public sealed record ThreadRuntimeStateDto(
    ThreadJournalCursor ObservedCursor,
    ThreadExecutionDto? ActiveExecution,
    IReadOnlyList<PendingAgentRequestDto> PendingRequests);

/// <summary>A request waiting for an answer.</summary>
/// <param name="Request">The request event.</param>
/// <param name="CreatedAt">When it was asked.</param>
/// <param name="Thread">The thread that asked it; its answer goes there.</param>
public sealed record PendingAgentRequestDto(
    AgentEvent Request,
    DateTimeOffset CreatedAt,
    ThreadKey Thread);
