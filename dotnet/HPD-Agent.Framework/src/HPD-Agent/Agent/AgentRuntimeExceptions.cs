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

/// <summary>Raised when an operation needs a thread with no live execution, and one is running.</summary>
public sealed class ThreadExecutionActiveException(ThreadKey thread, string threadExecutionId)
    : InvalidOperationException($"Thread '{thread.ThreadId}' has the live execution '{threadExecutionId}'.")
{
    /// <summary>The busy thread.</summary>
    public ThreadKey Thread { get; } = thread;

    /// <summary>The execution running on it.</summary>
    public string ThreadExecutionId { get; } = threadExecutionId;
}
