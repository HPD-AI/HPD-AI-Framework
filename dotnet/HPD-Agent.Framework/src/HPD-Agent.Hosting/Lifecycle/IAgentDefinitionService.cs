using HPD.Agent.Hosting.Data;

namespace HPD.Agent.Hosting.Lifecycle;

/// <summary>Maps <see cref="AgentRuntime.Agents"/> to the wire contract.</summary>
/// <remarks>
/// A refused definition is a validation error keyed by its error code: <c>agent_definition_process_local</c> and the
/// <see cref="AgentCompositionErrorCodes"/> values, each error naming its definition path; errors without a code are
/// under <c>config</c>. Changing a code agent's id is a conflict with the code <c>agent_definition_read_only</c>.
/// </remarks>
public interface IAgentDefinitionService
{
    /// <summary>Saves a new stored agent (<see cref="AgentDefinitions.CreateAsync"/>).</summary>
    /// <returns>
    /// The created definition; a validation error for a refused definition; a conflict with
    /// <c>agent_definition_read_only</c> for a code agent's id or <c>agent_definition_exists</c> for a stored one.
    /// </returns>
    Task<AgentServiceResult<AgentDefinitionDto>> CreateAgentAsync(
        CreateAgentRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>Lists every definition, code agents first (<see cref="AgentDefinitions.ListAsync"/>).</summary>
    Task<IReadOnlyList<AgentDefinitionDto>> ListAgentsAsync(
        CancellationToken cancellationToken = default);

    /// <summary>Reads one definition (<see cref="AgentDefinitions.GetAsync"/>); null when no agent has the id.</summary>
    Task<AgentDefinitionDto?> GetAgentAsync(
        string agentId,
        CancellationToken cancellationToken = default);

    /// <summary>Patches a stored agent (<see cref="AgentDefinitions.UpdateAsync"/>).</summary>
    /// <returns>
    /// The updated definition; not found; a validation error for a refused definition; a conflict with
    /// <c>agent_definition_read_only</c> for a code agent or <c>agent_definition_changed</c> when the stored agent
    /// changed after it was read.
    /// </returns>
    Task<AgentServiceResult<AgentDefinitionDto>> UpdateAgentAsync(
        string agentId,
        UpdateAgentRequest request,
        CancellationToken cancellationToken = default);

    /// <summary>Deletes a stored agent (<see cref="AgentDefinitions.DeleteAsync"/>).</summary>
    /// <returns>Success; not found; a conflict with <c>agent_definition_read_only</c> for a code agent.</returns>
    Task<AgentServiceResult> DeleteAgentAsync(
        string agentId,
        CancellationToken cancellationToken = default);
}
