namespace HPD.Agent.Hosting.Lifecycle;

/// <summary>The error codes the session, thread, execution, and content services attach to a not-found or conflict result.</summary>
public static class ThreadServiceErrorCodes
{
    /// <summary>The session does not exist.</summary>
    public const string SessionNotFound = "SessionNotFound";

    /// <summary>The thread does not exist in the session.</summary>
    public const string ThreadNotFound = "ThreadNotFound";

    /// <summary>The agent named by the request does not exist.</summary>
    public const string AgentNotFound = "AgentNotFound";

    /// <summary>The thread execution does not exist.</summary>
    public const string ThreadExecutionNotFound = "ThreadExecutionNotFound";

    /// <summary>The agent definition does not exist.</summary>
    public const string AgentDefinitionNotFound = "AgentDefinitionNotFound";

    /// <summary>The operation named by a cancel does not exist on the thread.</summary>
    public const string OperationNotFound = "OperationNotFound";

    /// <summary>The content does not exist in the thread.</summary>
    public const string ContentNotFound = "ContentNotFound";

    /// <summary>A thread with the id already exists in the session.</summary>
    public const string ThreadAlreadyExists = "ThreadAlreadyExists";
}
