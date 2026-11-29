using HPD.Agent.Hosting.Lifecycle;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Hosting.Tests.Infrastructure;

/// <summary>Hosted runtimes over test stores.</summary>
internal static class TestHosting
{
    /// <summary>
    /// Hosts a runtime whose default agent is <paramref name="agentId"/>. Every agent it builds resolves the
    /// "test" provider to <paramref name="chatClient"/>.
    /// </summary>
    public static HPDAgentHost Create(
        ISessionStore sessionStore,
        IAgentStore? agentStore = null,
        string agentId = "test-agent",
        IChatClient? chatClient = null,
        HPDAgentHostTransportOptions? transport = null,
        HPD.Agent.Serialization.AgentEventComposition? events = null)
    {
        var runtime = new AgentRuntimeBuilder(TestChatProviderComposition.Create(chatClient ?? new FakeChatClient()))
            .WithEventComposition(events ?? HPD.Agent.Serialization.CoreAgentEventComposition.Instance)
            .WithSessionStore(sessionStore)
            .WithAgentStore(agentStore ?? new InMemoryAgentStore())
            .AddAgent(agentId, new AgentConfig { Name = agentId, Clients = new AgentClientsConfig { Chat = TestChatProviderComposition.Chat() } })
            .BuildAsync()
            .GetAwaiter()
            .GetResult();
        return new HPDAgentHost(runtime, transport);
    }

    /// <summary>Creates a session with its main thread.</summary>
    public static async Task<(string SessionId, string ThreadId)> CreateSessionAsync(
        this HPDAgentHost host, string? sessionId = null)
        => (await host.Runtime.CreateSessionAsync(sessionId).ConfigureAwait(false), "main");

    /// <summary>Saves a stored definition under a new id.</summary>
    public static Task<AgentDefinitionInfo> CreateDefinitionAsync(this HPDAgentHost host, AgentConfig config)
        => host.Runtime.Agents.CreateAsync(Guid.NewGuid().ToString("N"), config);
}
