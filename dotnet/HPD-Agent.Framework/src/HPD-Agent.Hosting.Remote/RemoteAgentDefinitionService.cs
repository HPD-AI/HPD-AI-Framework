using System.Net;
using HPD.Agent.Client;
using HPD.Agent.Hosting.Data;
using HPD.Agent.Hosting.Lifecycle;

namespace HPD.Agent.Hosting.Remote;

/// <summary>Agent definitions over <c>/agents</c>. A missing agent is <c>null</c> where the in-process service answers <c>null</c>.</summary>
internal sealed class RemoteAgentDefinitionService(RemoteContext context) : IAgentDefinitionService
{
    public Task<AgentServiceResult<AgentDefinitionDto>> CreateAgentAsync(
        CreateAgentRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.AgentId);
        return context.SendAsync<AgentDefinitionDto>(
            HttpMethod.Post, "/agents", null, context.Body(request), cancellationToken);
    }

    public async Task<IReadOnlyList<AgentDefinitionDto>> ListAgentsAsync(CancellationToken cancellationToken = default) =>
        await context.Transport.SendJsonAsync(
                HttpMethod.Get, "/agents", query: null, body: null, replaySafe: false,
                context.Info<List<AgentDefinitionDto>>(), cancellationToken)
            .ConfigureAwait(false);

    public Task<AgentDefinitionDto?> GetAgentAsync(string agentId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        return context.Transport.SendJsonOrDefaultAsync(
            HttpMethod.Get,
            $"/agents/{RemoteContext.Segment(agentId)}",
            query: null,
            context.Info<AgentDefinitionDto>(),
            cancellationToken);
    }

    public Task<AgentServiceResult<AgentDefinitionDto>> UpdateAgentAsync(
        string agentId,
        UpdateAgentRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        ArgumentNullException.ThrowIfNull(request);
        return context.SendAsync<AgentDefinitionDto>(
            HttpMethod.Patch, $"/agents/{RemoteContext.Segment(agentId)}", null, context.Body(request), cancellationToken);
    }

    public Task<AgentServiceResult> DeleteAgentAsync(string agentId, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agentId);
        return context.SendAsync(
            HttpMethod.Delete, $"/agents/{RemoteContext.Segment(agentId)}", null, null, cancellationToken);
    }
}
