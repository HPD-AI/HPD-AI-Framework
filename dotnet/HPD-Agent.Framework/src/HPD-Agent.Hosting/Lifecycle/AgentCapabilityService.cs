using System.Diagnostics;
using HPD.Agent.Hosting.Data;

namespace HPD.Agent.Hosting.Lifecycle;

/// <summary>Reads the capabilities an agent exposes to its model.</summary>
public interface IAgentCapabilityService
{
    /// <summary>Returns the agent's capabilities grouped by ToolHarness.</summary>
    /// <param name="agentId">The agent to inspect.</param>
    /// <param name="cancellationToken">Cancels inspection.</param>
    /// <returns>NotFound for an unknown agent.</returns>
    /// <exception cref="AgentBuildFailedException">The agent's runtime could not be built.</exception>
    Task<AgentServiceResult<AgentCapabilitiesDto>> GetCapabilitiesAsync(
        string agentId,
        CancellationToken cancellationToken = default);
}

/// <summary>Maps <see cref="AgentRuntime.InspectCapabilitiesAsync(string, CancellationToken)"/> to the wire contract.</summary>
public sealed class AgentCapabilityService : IAgentCapabilityService
{
    private readonly HPDAgentHost _host;

    public AgentCapabilityService(HPDAgentHost host)
    {
        _host = host ?? throw new ArgumentNullException(nameof(host));
    }

    public async Task<AgentServiceResult<AgentCapabilitiesDto>> GetCapabilitiesAsync(
        string agentId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        var runtime = _host.Runtime;
        if (await runtime.Agents.GetAsync(agentId, cancellationToken).ConfigureAwait(false) is null)
            return AgentServiceResult<AgentCapabilitiesDto>.NotFoundWith(
                ThreadServiceErrorCodes.AgentNotFound,
                $"Agent '{agentId}' was not found.");

        var snapshot = await runtime.InspectCapabilitiesAsync(agentId, cancellationToken).ConfigureAwait(false);

        return AgentServiceResult<AgentCapabilitiesDto>.Success(
            Project(agentId, snapshot));
    }

    internal static AgentCapabilitiesDto Project(string agentId, AgentCapabilityInspectionSnapshot snapshot)
    {
        // A harness container is the harness itself, not one of its functions.
        var functions = snapshot.Functions
            .Where(static capability => capability.Kind != HPDCapabilityKind.ToolHarnessActivation)
            .ToArray();
        var owned = functions
            .Where(static capability => !string.IsNullOrEmpty(capability.OwnerHarnessIdentity))
            .ToLookup(static capability => capability.OwnerHarnessIdentity!, StringComparer.Ordinal);

        var harnesses = snapshot.Harnesses
            .Select(harness => new ToolHarnessCapabilitiesDto(
                harness.Id,
                harness.Name,
                harness.Description,
                harness.Collapsed,
                owned[harness.Id].Select(ProjectFunction).OrderBy(static item => item.Name, StringComparer.Ordinal).ToArray(),
                harness.SubAgents,
                harness.McpServers,
                harness.Skills))
            .ToArray();

        // The agent reports every harness that owns one of its functions. A miss is a core bug.
        Debug.Assert(
            owned.All(group => snapshot.Harnesses.Any(harness => harness.Id == group.Key)),
            "A capability names an owner the agent does not report as attached.");

        var standalone = functions
            .Where(static capability => string.IsNullOrEmpty(capability.OwnerHarnessIdentity))
            .Select(ProjectFunction)
            .OrderBy(static item => item.Name, StringComparer.Ordinal)
            .ToArray();

        return new AgentCapabilitiesDto(
            agentId,
            snapshot.Epoch,
            harnesses,
            new StandaloneCapabilitiesDto(
                standalone.Where(static item => item.Kind != CapabilityFunctionKind.SubAgent).ToArray(),
                standalone.Where(static item => item.Kind == CapabilityFunctionKind.SubAgent).ToArray()));
    }

    private static CapabilityFunctionDto ProjectFunction(AgentCapabilityInspection capability) =>
        new(
            capability.Id.Value,
            capability.Name,
            capability.Description,
            ProjectKind(capability),
            capability.Permission?.RequiresPermission == true,
            capability.ParentContainerIds.Count > 0,
            capability.ParentContainerIds.Select(static id => id.Value).ToArray(),
            capability.InputSchema,
            capability.Actions
                .Select(static action => new CapabilityActionDto(
                    action.Name,
                    action.Description,
                    action.Permission.RequiresPermission,
                    action.InputSchema))
                .ToArray());

    private static CapabilityFunctionKind ProjectKind(AgentCapabilityInspection capability) =>
        capability.IsSubAgent
            ? CapabilityFunctionKind.SubAgent
            : capability.Kind switch
            {
                HPDCapabilityKind.FunctionActivation => CapabilityFunctionKind.Container,
                HPDCapabilityKind.SkillActivation or
                    HPDCapabilityKind.SkillResource or
                    HPDCapabilityKind.SkillScript => CapabilityFunctionKind.Skill,
                HPDCapabilityKind.SubAgent => CapabilityFunctionKind.SubAgent,
                HPDCapabilityKind.Workflow => CapabilityFunctionKind.Workflow,
                HPDCapabilityKind.Mcp => CapabilityFunctionKind.Mcp,
                HPDCapabilityKind.OpenApi => CapabilityFunctionKind.OpenApi,
                _ => CapabilityFunctionKind.Function
            };
}
