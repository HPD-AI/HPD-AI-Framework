namespace HPD.Agent.Hosting.Data;

/// <summary>One execution of a thread, as <see cref="AgentExecutions"/> reads it.</summary>
/// <param name="ThreadExecutionId">The execution id.</param>
/// <param name="AgentId">The agent that ran the execution.</param>
/// <param name="SessionId">The session of the thread.</param>
/// <param name="ThreadId">The thread the execution owned.</param>
/// <param name="Status">One of the <see cref="ThreadExecutionStatus"/> values.</param>
/// <param name="StartedAt">When the execution started.</param>
/// <param name="FinishedAt">When the execution finished, or null while it is live or was interrupted.</param>
/// <param name="Error">The failure, when the execution failed.</param>
/// <param name="Operations">The operations the execution registered, oldest first.</param>
/// <param name="Models">The distinct provider and model pairs the execution called, in the order it first used them.</param>
public sealed record ThreadExecutionDto(
    string ThreadExecutionId,
    string AgentId,
    string SessionId,
    string ThreadId,
    string Status,
    DateTimeOffset StartedAt,
    DateTimeOffset? FinishedAt,
    ThreadExecutionErrorDto? Error,
    IReadOnlyList<ThreadExecutionOperationDto> Operations,
    IReadOnlyList<ThreadExecutionModelDto> Models);

/// <summary>One model an execution called.</summary>
/// <param name="ProviderKey">The provider that served the call, or null when the client did not report one.</param>
/// <param name="ModelId">The model that answered, or null when the client did not report one.</param>
public sealed record ThreadExecutionModelDto(
    string? ProviderKey,
    string? ModelId);

public sealed record ThreadExecutionCancellationDto(
    string ThreadExecutionId,
    string Status,
    bool CancellationApplied);

public sealed record ThreadExecutionErrorDto(
    string? Type,
    string? Message);

/// <summary>Projects one authoritative operation aggregate without runtime hooks or credentials.</summary>
public sealed record ThreadExecutionOperationDto(
    string OperationId,
    string? ProviderOperationId,
    string Name,
    string SourceKind,
    string ProviderStatus,
    string ObservationStatus,
    string ControlKind,
    string ControlCapabilities,
    string? ControlHandleId,
    long Version,
    DateTimeOffset RegisteredAt,
    DateTimeOffset? StartedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? FinishedAt,
    string? CompletionSummary,
    IReadOnlyList<string>? ArtifactReferences,
    string? FailureCode,
    string? FailureMessage,
    IReadOnlyDictionary<string, string>? Metadata);
