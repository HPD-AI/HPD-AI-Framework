using HPD.Agent;
using HPD.Agent.Hosting.Lifecycle;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Bots.Tests.TestInfrastructure;

/// <summary>Hosted runtimes for adapter tests.</summary>
internal static class TestHosts
{
    /// <summary>Hosts an agent the test built.</summary>
    public static HPDAgentHost For(AgentRuntime runtime) => new(runtime);

    /// <summary>A host that is registered but never started, for adapter tests that never run a turn.</summary>
    public static HPDAgentHost Unstarted() =>
        new("test", _ => throw new NotSupportedException("This adapter test does not start an agent runtime."));

    /// <summary>Hosts an idle agent over <paramref name="store"/>.</summary>
    public static async Task<HPDAgentHost> OverStoreAsync(ISessionStore store, string agentId = "test-agent")
    {
        var agent = await new AgentRuntimeBuilder()
            .WithEventComposition(HPD.Agent.Serialization.CoreAgentEventComposition.Instance)
            .WithSessionStore(store)
            .AddAgent(agentId, new AgentConfig { Name = agentId }
                .WithChatClient(new IdleChatClient()))
            .BuildAsync();
        return new HPDAgentHost(agent);
    }

    private sealed class IdleChatClient : IChatClient
    {
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")));

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.CompletedTask;
            yield return new ChatResponseUpdate(ChatRole.Assistant, "ok");
        }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(ChatClientMetadata) ? new ChatClientMetadata("idle", null, "idle") : null;

        public void Dispose() { }
    }
}
