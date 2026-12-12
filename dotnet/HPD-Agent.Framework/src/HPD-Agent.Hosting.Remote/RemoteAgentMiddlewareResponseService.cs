using System.Text.Json;
using HPD.Agent.Hosting.Lifecycle;

namespace HPD.Agent.Hosting.Remote;

/// <summary>Middleware responses over <c>/sessions/{sessionId}/threads/{threadId}/responses</c>.</summary>
internal sealed class RemoteAgentMiddlewareResponseService(RemoteContext context) : IAgentMiddlewareResponseService
{
    public async Task<AgentServiceResult<AgentRespondResult>> AnswerRequestAsync(
        string sessionId,
        string threadId,
        IAgentResponseEvent response,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(response);
        if (response is not AgentEvent agentResponse)
            throw new ArgumentException("Hosted request responses must be AgentEvents.", nameof(response));

        using var envelope = JsonDocument.Parse(context.EventCodec.Serialize(agentResponse));
        return await context.SendAsync<AgentRespondResult>(
                HttpMethod.Post,
                RemoteAgentThreadService.ThreadPath(sessionId, threadId) + "/responses",
                null,
                envelope.RootElement.Clone(),
                cancellationToken)
            .ConfigureAwait(false);
    }
}
