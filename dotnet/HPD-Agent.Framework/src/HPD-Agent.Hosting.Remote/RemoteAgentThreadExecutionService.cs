using System.Globalization;
using HPD.Agent.Hosting.Data;
using HPD.Agent.Hosting.Lifecycle;

namespace HPD.Agent.Hosting.Remote;

/// <summary>Thread executions over <c>/executions</c> and <c>/sessions/{sessionId}/threads/{threadId}/executions</c>.</summary>
internal sealed class RemoteAgentThreadExecutionService(RemoteContext context) : IAgentThreadExecutionService
{
    public async Task<AgentServiceResult<IReadOnlyList<ThreadExecutionDto>>> ListExecutionsAsync(
        string sessionId,
        string threadId,
        CancellationToken cancellationToken = default)
    {
        var result = await context.SendAsync<List<ThreadExecutionDto>>(
                HttpMethod.Get, RemoteAgentThreadService.ThreadPath(sessionId, threadId) + "/executions", null, null, cancellationToken)
            .ConfigureAwait(false);
        return RemoteAgentThreadService.Widen(result);
    }

    public async Task<AgentServiceResult<IReadOnlyList<ThreadExecutionDto>>> QueryExecutionsAsync(
        string agentId,
        string? sessionId,
        int? limit,
        CancellationToken cancellationToken = default)
    {
        var query = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            ["agentId"] = agentId,
            ["sessionId"] = sessionId,
            ["limit"] = limit?.ToString(CultureInfo.InvariantCulture)
        };
        var result = await context.SendAsync<List<ThreadExecutionDto>>(
                HttpMethod.Get, "/executions", query, null, cancellationToken)
            .ConfigureAwait(false);
        return RemoteAgentThreadService.Widen(result);
    }

    public Task<AgentServiceResult<ThreadExecutionDto>> GetExecutionAsync(
        string sessionId,
        string threadId,
        string threadExecutionId,
        CancellationToken cancellationToken = default)
    {
        return context.SendAsync<ThreadExecutionDto>(
            HttpMethod.Get, ExecutionPath(sessionId, threadId, threadExecutionId), null, null, cancellationToken);
    }

    public Task<AgentServiceResult<ThreadExecutionCancellationDto>> CancelExecutionAsync(
        string sessionId,
        string threadId,
        string threadExecutionId,
        CancellationToken cancellationToken = default)
    {
        return context.SendAsync<ThreadExecutionCancellationDto>(
            HttpMethod.Post, ExecutionPath(sessionId, threadId, threadExecutionId) + "/cancel", null, null, cancellationToken);
    }

    private static string ExecutionPath(string sessionId, string threadId, string threadExecutionId) =>
        $"{RemoteAgentThreadService.ThreadPath(sessionId, threadId)}/executions/{RemoteContext.Segment(threadExecutionId)}";
}
