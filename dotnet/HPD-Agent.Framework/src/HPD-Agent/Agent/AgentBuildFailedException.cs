namespace HPD.Agent;

/// <summary>
/// An agent's runtime could not be built from its definition. The message names only the agent;
/// the builder's error is the inner exception.
/// </summary>
public sealed class AgentBuildFailedException : Exception
{
    /// <summary>Creates the exception for <paramref name="agentId"/>.</summary>
    /// <param name="agentId">The agent that failed to build.</param>
    /// <param name="innerException">The builder's error.</param>
    public AgentBuildFailedException(string agentId, Exception innerException)
        : base($"Agent '{agentId}' could not be built.", innerException)
    {
        AgentId = agentId;
    }

    /// <summary>Gets the agent that failed to build.</summary>
    public string AgentId { get; }
}
