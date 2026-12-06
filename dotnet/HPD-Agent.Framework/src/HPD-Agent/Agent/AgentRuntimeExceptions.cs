namespace HPD.Agent;

/// <summary>Raised when a definition is created under an id the agent store already has.</summary>
public sealed class AgentDefinitionExistsException(string agentId)
    : InvalidOperationException($"Agent definition '{agentId}' already exists.")
{
    /// <summary>The id that is taken.</summary>
    public string AgentId { get; } = agentId;
}

/// <summary>Raised when a code-declared definition is created over, updated, or deleted.</summary>
public sealed class AgentDefinitionReadOnlyException(string agentId, string owner)
    : InvalidOperationException($"Agent definition '{agentId}' is declared in code by '{owner}' and cannot be changed.")
{
    /// <summary>The code-owned id.</summary>
    public string AgentId { get; } = agentId;

    /// <summary>What declares it: <c>runtime</c> for an agent registered on the runtime builder, or the harness capability.</summary>
    public string Owner { get; } = owner;
}

/// <summary>
/// Raised when an input or operation names no agent and the runtime has no default agent, as in a runtime with no
/// code agents. Name the agent (<see cref="AgentInputEvent.AgentId"/>), or register a default with
/// <see cref="AgentRuntimeBuilder.AddAgent(string, AgentConfig, bool)"/>.
/// </summary>
public sealed class NoDefaultAgentException()
    : InvalidOperationException(
        "The input names no agent and the runtime has no default agent. Name an agent with AgentId, or " +
        "register a default agent with AgentRuntimeBuilder.AddAgent(id, config, isDefault: true).");

/// <summary>Raised when a thread is created under an id its session already has.</summary>
public sealed class ThreadExistsException(ThreadKey thread)
    : InvalidOperationException($"Thread '{thread.ThreadId}' already exists in session '{thread.SessionId}'.")
{
    /// <summary>The thread id that is taken.</summary>
    public ThreadKey Thread { get; } = thread;
}

/// <summary>Raised when a thread with forked children is deleted without deleting them too.</summary>
public sealed class ThreadHasChildrenException(ThreadKey thread, IReadOnlyList<string> childThreadIds)
    : InvalidOperationException(
        $"Thread '{thread.ThreadId}' has {childThreadIds.Count} child threads ({string.Join(", ", childThreadIds)}). " +
        "Delete them first or delete recursively.")
{
    /// <summary>The thread that was to be deleted.</summary>
    public ThreadKey Thread { get; } = thread;

    /// <summary>Its direct child threads.</summary>
    public IReadOnlyList<string> ChildThreadIds { get; } = childThreadIds;
}

/// <summary>Raised when a message is replaced that its thread does not hold.</summary>
public sealed class ThreadMessageNotFoundException(ThreadKey thread, string messageId)
    : InvalidOperationException(
        $"Thread '{thread.ThreadId}' in session '{thread.SessionId}' has no message '{messageId}'. " +
        "Replace a message the thread holds; its history lists their IDs.")
{
    /// <summary>The thread that was searched.</summary>
    public ThreadKey Thread { get; } = thread;

    /// <summary>The message ID it does not hold.</summary>
    public string MessageId { get; } = messageId;
}

/// <summary>
/// Raised when a user message carries a <c>MessageId</c> its thread already holds, or that another message of the
/// same input carries.
/// </summary>
public sealed class ThreadMessageExistsException(ThreadKey thread, string messageId)
    : InvalidOperationException(
        $"Thread '{thread.ThreadId}' in session '{thread.SessionId}' already has message '{messageId}'. " +
        "Give each new message its own MessageId, or leave it empty so one is assigned. " +
        "To resend an input safely, repeat its ClientInputId instead.")
{
    /// <summary>The thread that holds the message.</summary>
    public ThreadKey Thread { get; } = thread;

    /// <summary>The message ID that is taken.</summary>
    public string MessageId { get; } = messageId;
}

/// <summary>Raised when an operation needs a thread with no live execution, and one is running.</summary>
public sealed class ThreadExecutionActiveException(ThreadKey thread, string threadExecutionId)
    : InvalidOperationException($"Thread '{thread.ThreadId}' has the live execution '{threadExecutionId}'.")
{
    /// <summary>The busy thread.</summary>
    public ThreadKey Thread { get; } = thread;

    /// <summary>The execution running on it.</summary>
    public string ThreadExecutionId { get; } = threadExecutionId;
}

/// <summary>
/// Raised when a definition with process-local members is created or updated as a stored definition. A stored
/// definition is data only; its live instances and delegates cannot leave the process.
/// </summary>
/// <remarks>
/// Each entry of <see cref="Validation.ValidationException.Errors"/> starts with <see cref="ErrorCode"/> and names one
/// part's path. <see cref="AgentDefinitions.Validate"/> reports the same errors.
/// </remarks>
public sealed class AgentDefinitionProcessLocalException : Validation.ValidationException
{
    /// <summary>The error code of the refusal: <c>agent_definition_process_local</c>.</summary>
    public const string ErrorCode = "agent_definition_process_local";

    /// <summary>Creates the refusal for the process-local parts a definition carries.</summary>
    public AgentDefinitionProcessLocalException(IReadOnlyList<ProcessLocalPart> parts)
        : base((parts ?? throw new ArgumentNullException(nameof(parts))).Select(Error).ToList())
    {
        if (parts.Count == 0)
            throw new ArgumentException("At least one process-local part is required.", nameof(parts));
        Parts = parts;
        Paths = parts.Select(static part => part.Path).ToList();
    }

    /// <summary>The process-local parts the definition carries.</summary>
    public IReadOnlyList<ProcessLocalPart> Parts { get; }

    /// <summary>The paths of the process-local parts, in definition order.</summary>
    public IReadOnlyList<string> Paths { get; }

    internal static string Error(ProcessLocalPart part) =>
        $"{ErrorCode}: '{part.Path}' is process-local and cannot be stored ({part.Description}).";
}
