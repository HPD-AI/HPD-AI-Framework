using HPD.Agent.Middleware;
using HPD.Events.Core;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.SubAgents;

/// <summary>A subagent resolves its own transport; it never inherits its parent's.</summary>
public sealed class SubAgentTransportTests
{
    [Fact]
    public void ChildClients_DoNotInheritTheParentRealtimeTransport()
    {
        var parentConfig = new AgentConfig { Name = "parent" }.WithTransport(AgentModelTransportMode.Realtime);
        var parentRun = new AgentRunConfig
        {
            Clients = new AgentClientsConfig { Transport = AgentModelTransportMode.Realtime }
        };
        var context = ParentContext(parentConfig, parentRun);

        var clients = SubAgentRuntime.ResolveChildClients(new AgentConfig { Name = "worker" }, null, context);

        // Unset here, so the child's own definition, then the runtime default, then Chat decide when it runs.
        Assert.Null(clients.Transport);
    }

    [Fact]
    public void ChildClients_KeepTheTransportTheCallerSelectsForTheChildRun()
    {
        var context = ParentContext(
            new AgentConfig { Name = "parent" }.WithTransport(AgentModelTransportMode.Chat),
            new AgentRunConfig());
        var childRun = new SubAgentRunConfig
        {
            Clients = new AgentClientsConfig { Transport = AgentModelTransportMode.Realtime }
        };

        var clients = SubAgentRuntime.ResolveChildClients(new AgentConfig { Name = "worker" }, childRun, context);

        Assert.Equal(AgentModelTransportMode.Realtime, clients.Transport);
    }

    private static FunctionExecutionContext ParentContext(AgentConfig parentConfig, AgentRunConfig parentRun)
    {
        var function = AIFunctionFactory.Create((string value) => value,
            new AIFunctionFactoryOptions { Name = "SubAgents" });
        var state = AgentLoopState.InitialSafe([], "run", "conversation", "parent");
        var agentContext = new AgentContext(
            "parent",
            "conversation",
            state,
            new EventCoordinator(),
            session: null,
            thread: null,
            CancellationToken.None,
            config: parentConfig);
        var before = agentContext.AsBeforeFunction(
            function,
            "tool-call",
            new Dictionary<string, object?>(),
            parentRun,
            null,
            null);
        return new FunctionExecutionContext(before, new FunctionRequest
        {
            Function = function,
            CallId = "tool-call",
            Arguments = new Dictionary<string, object?>(),
            State = state,
            ResultMetadata = new ToolResultMetadata(),
            EventCoordinator = agentContext.EventCoordinator
        });
    }
}
