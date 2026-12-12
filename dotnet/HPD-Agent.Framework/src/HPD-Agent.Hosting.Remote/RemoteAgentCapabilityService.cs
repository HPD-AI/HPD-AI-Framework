using System.Net;
using HPD.Agent.Client;
using HPD.Agent.Hosting.Data;
using HPD.Agent.Hosting.Lifecycle;

namespace HPD.Agent.Hosting.Remote;

/// <summary>Agent capabilities over <c>/agents/{agentId}/capabilities</c>.</summary>
internal sealed class RemoteAgentCapabilityService(RemoteContext context) : IAgentCapabilityService
{
    /// <exception cref="AgentBuildFailedException">The server could not build the agent (500 with <c>agent_build_failed</c>).</exception>
    public async Task<AgentServiceResult<AgentCapabilitiesDto>> GetCapabilitiesAsync(
        string agentId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        try
        {
            return await context.SendAsync<AgentCapabilitiesDto>(
                    HttpMethod.Get, $"/agents/{RemoteContext.Segment(agentId)}/capabilities", null, null, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (HpdAgentApiException exception) when (
            exception.StatusCode == HttpStatusCode.InternalServerError && exception.Code == "agent_build_failed")
        {
            throw new AgentBuildFailedException(agentId, exception);
        }
    }
}
