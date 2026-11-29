namespace HPD.Agent.TUI.Runtime;

public interface IAgentTuiAgentDefinitionRuntime
{
    bool CanSwitchAgents { get; }

    Task<IReadOnlyList<AgentTuiAgentInfo>> ListAgentsAsync(
        CancellationToken cancellationToken = default);

    Task<AgentTuiAgentInfo?> GetAgentAsync(
        string agentId,
        CancellationToken cancellationToken = default);

    Task<AgentTuiAgentInfo> CreateAgentAsync(
        AgentTuiCreateAgentRequest request,
        CancellationToken cancellationToken = default);

    Task<AgentTuiAgentInfo> UpdateAgentAsync(
        string agentId,
        AgentTuiUpdateAgentRequest request,
        CancellationToken cancellationToken = default);

    Task DeleteAgentAsync(
        string agentId,
        CancellationToken cancellationToken = default);
}

public interface IAgentTuiAgentRuntime : IAgentTuiAgentDefinitionRuntime
{
}

public sealed record AgentTuiCreateAgentRequest(
    string AgentId,
    AgentConfig Config,
    IReadOnlyDictionary<string, object?>? Metadata = null);

public sealed record AgentTuiUpdateAgentRequest(
    AgentConfig Config);

/// <summary>One agent definition the runtime runs, as the TUI lists it.</summary>
/// <param name="Id">The agent id.</param>
/// <param name="Name">The definition's name, or its id when it has none.</param>
/// <param name="Source">Where the definition comes from: code (read-only) or the agent store.</param>
/// <param name="CreatedAt">When a stored agent was created; null for a code agent.</param>
/// <param name="UpdatedAt">When a stored agent was last saved; null for a code agent.</param>
/// <param name="Metadata">A stored agent's metadata.</param>
/// <param name="Config">The definition's portable part.</param>
/// <param name="IsDefault">Whether the runtime runs this agent for input that names none.</param>
public sealed record AgentTuiAgentInfo(
    string Id,
    string Name,
    AgentDefinitionSource Source,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? UpdatedAt,
    IReadOnlyDictionary<string, object?>? Metadata = null,
    AgentConfig? Config = null,
    bool IsDefault = false);
