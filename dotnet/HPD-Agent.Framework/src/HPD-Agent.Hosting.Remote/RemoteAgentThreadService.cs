using HPD.Agent.Hosting.Data;
using HPD.Agent.Hosting.Lifecycle;

namespace HPD.Agent.Hosting.Remote;

/// <summary>Threads over <c>/sessions/{sessionId}/threads</c>. Threads know only threads: no route or DTO names an agent.</summary>
internal sealed class RemoteAgentThreadService(RemoteContext context) : IAgentThreadService
{
    public async Task<AgentServiceResult<IReadOnlyList<ThreadDto>>> ListThreadsAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        var result = await context.SendAsync<List<ThreadDto>>(
                HttpMethod.Get, $"/sessions/{RemoteContext.Segment(sessionId)}/threads", null, null, cancellationToken)
            .ConfigureAwait(false);
        return Widen(result);
    }

    public Task<AgentServiceResult<ThreadGraphDto>> GetThreadGraphAsync(
        string sessionId,
        CancellationToken cancellationToken = default)
    {
        return context.SendAsync<ThreadGraphDto>(
            HttpMethod.Get, $"/sessions/{RemoteContext.Segment(sessionId)}/thread-graph", null, null, cancellationToken);
    }

    public Task<AgentServiceResult<ThreadDto>> GetThreadAsync(
        string sessionId,
        string threadId,
        CancellationToken cancellationToken = default)
    {
        return context.SendAsync<ThreadDto>(HttpMethod.Get, ThreadPath(sessionId, threadId), null, null, cancellationToken);
    }

    public Task<AgentServiceResult<ThreadDto>> CreateThreadAsync(
        string sessionId,
        CreateThreadRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return context.SendAsync<ThreadDto>(
            HttpMethod.Post, $"/sessions/{RemoteContext.Segment(sessionId)}/threads", null, context.Body(request), cancellationToken);
    }

    public Task<AgentServiceResult<ThreadForkResultDto>> ForkThreadAsync(
        string sessionId,
        string threadId,
        ForkThreadRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return context.SendAsync<ThreadForkResultDto>(
            HttpMethod.Post, ThreadPath(sessionId, threadId) + "/fork", null, context.Body(request), cancellationToken);
    }

    public Task<AgentServiceResult<ThreadDto>> UpdateThreadAsync(
        string sessionId,
        string threadId,
        UpdateThreadRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        return context.SendAsync<ThreadDto>(
            HttpMethod.Patch, ThreadPath(sessionId, threadId), null, context.Body(request), cancellationToken);
    }

    public Task<AgentServiceResult> DeleteThreadAsync(
        string sessionId,
        string threadId,
        bool recursive = false,
        CancellationToken cancellationToken = default)
    {
        return context.SendAsync(
            HttpMethod.Delete,
            ThreadPath(sessionId, threadId),
            recursive ? new Dictionary<string, string?> { ["recursive"] = "true" } : null,
            null,
            cancellationToken);
    }

    internal static string ThreadPath(string sessionId, string threadId) =>
        $"/sessions/{RemoteContext.Segment(sessionId)}/threads/{RemoteContext.Segment(threadId)}";

    internal static AgentServiceResult<IReadOnlyList<T>> Widen<T>(AgentServiceResult<List<T>> result) =>
        new(result.Status, result.Value, result.ErrorCode, result.ErrorMessage, result.ErrorMessages) { Errors = result.Errors };
}
