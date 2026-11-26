namespace HPD.Agent.Hosting.Lifecycle;

/// <summary>
/// Resolves durable thread runtimes through the hosting runtime cache.
/// </summary>
public sealed class HostedAgentRuntimeResolver(AgentManager agents) : IAgentRuntimeResolver
{
    /// <inheritdoc />
    public async Task<IAgentRuntimeLease> GetOrBuildAsync(
        string agentId,
        string sessionId,
        string threadId,
        CancellationToken cancellationToken = default)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var agent = await agents.GetOrBuildAgentRuntimeAsync(agentId, sessionId, threadId, cancellationToken)
                .ConfigureAwait(false);
            try
            {
                return new HostedLease(agent, agents.PinRuntime(agentId, sessionId, threadId));
            }
            catch (InvalidOperationException) when (attempt < 2)
            {
                // The runtime was retired between lookup and pin; build the current definition again.
            }
        }
        throw new InvalidOperationException("agent_runtime_pin_unavailable");
    }

    private sealed class HostedLease(Agent agent, IDisposable pin) : IAgentRuntimeLease
    {
        public Agent Agent { get; } = agent;
        public ValueTask DisposeAsync()
        {
            pin.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
