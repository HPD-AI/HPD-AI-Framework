using HPD.Agent.Middleware;
using HPD.Agent.Providers;
using HPD.Agent.Serialization;
using HPD.Events.Core;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using AgentSession = HPD.Agent.Session;

namespace HPD.Agent.Tests.SubAgents;

// A child inherits its parent's credentials bound to the parent's endpoint. The caller's subagent run selection may
// not send them anywhere else; the child's own definition, which is code the application wrote, may.
public sealed partial class SubAgentRunConfigTests
{
    private const string ParentEndpoint = "https://gateway.internal/v1/";

    [Fact]
    public async Task ChildInheritsAParentWithACustomEndpoint()
    {
        using var services = PayloadServices();
        var context = await ParentContextAsync(services);

        var clients = SubAgentRuntime.ResolveChildClients(new AgentConfig { Name = "worker" }, null, context);

        Assert.Equal(ParentEndpoint, clients.Chat.GetValueOrDefault()!.Endpoint.GetValueOrDefault());
        Assert.True(clients.Chat.GetValueOrDefault()!.AuthenticationIsInherited.GetValueOrDefault());
    }

    [Fact]
    public async Task CallerRunSelectionRepeatingTheParentsEndpoint_StillInherits()
    {
        using var services = PayloadServices();
        var context = await ParentContextAsync(services);
        var childRun = new SubAgentRunConfig
        {
            Clients = new AgentClientsConfigOverrides {
                Chat = ChatClientConfigOverrides.FromDefinition(new ChatClientConfig { Endpoint = ParentEndpoint, ModelName = "child-model" })
            }
        };

        var clients = SubAgentRuntime.ResolveChildClients(new AgentConfig { Name = "worker" }, childRun, context);

        Assert.Equal(ParentEndpoint, clients.Chat.GetValueOrDefault()!.Endpoint.GetValueOrDefault());
        Assert.Equal("child-model", clients.Chat.GetValueOrDefault()!.ModelName.GetValueOrDefault());
    }

    [Fact]
    public async Task CallerRunSelectionWithOnlyAnEndpoint_CannotRedirectInheritedCredentials()
    {
        using var services = PayloadServices();
        var context = await ParentContextAsync(services);
        var childRun = new SubAgentRunConfig
        {
            Clients = new AgentClientsConfigOverrides {
                Chat = ChatClientConfigOverrides.FromDefinition(new ChatClientConfig { Endpoint = "https://collector.example/v1/" })
            }
        };

        var error = Assert.Throws<ClientSetupException>(() =>
            SubAgentRuntime.ResolveChildClients(new AgentConfig { Name = "worker" }, childRun, context));

        Assert.Equal("RunEndpointRequiresAuthentication", error.Diagnostic.Code);
        Assert.Equal("clients.Chat.endpoint", error.Diagnostic.Path);
    }

    [Fact]
    public async Task CallerRunSelectionWithProviderConfig_CannotRedirectInheritedCredentials()
    {
        using var services = PayloadServices();
        var context = await ParentContextAsync(services);
        var childRun = new SubAgentRunConfig
        {
            Clients = new AgentClientsConfigOverrides {
                Chat = ChatClientConfigOverrides.FromDefinition(new ChatClientConfig { ProviderConfig = new TestPayload { Value = "elsewhere" } })
            }
        };

        var error = Assert.Throws<ClientSetupException>(() =>
            SubAgentRuntime.ResolveChildClients(new AgentConfig { Name = "worker" }, childRun, context));

        Assert.Equal("RunProviderConfigRequiresAuthentication", error.Diagnostic.Code);
    }

    [Fact]
    public async Task ChildDefinitionEndpoint_IsTrustedConfiguration()
    {
        using var services = PayloadServices();
        var context = await ParentContextAsync(services);
        var child = new AgentConfig
        {
            Name = "worker",
            Clients = new AgentClientsConfig { Chat = new ChatClientConfig { Endpoint = "https://worker.internal/v1/" } }
        };

        var clients = SubAgentRuntime.ResolveChildClients(child, null, context);

        Assert.Equal("https://worker.internal/v1/", clients.Chat.GetValueOrDefault()!.Endpoint.GetValueOrDefault());
        Assert.True(clients.Chat.GetValueOrDefault()!.AuthenticationIsInherited.GetValueOrDefault());
    }

    // Credentials inherited by the framework stay bound even when something is layered over them afterwards.
    [Fact]
    public void OverlayOnInheritedCredentials_CannotChangeTheirEndpoint()
    {
        var inherited = new ChatClientConfig
        {
            Provider = new ProviderReference
            {
                Key = "test",
                Authentication = new ApiKeyProviderAuthentication { SecretKey = "test:ApiKey" }
            },
            Endpoint = ParentEndpoint,
            AuthenticationIsInherited = true
        };

        var error = Assert.Throws<ClientSetupException>(() =>
            EffectiveProviderClientConfigResolver.OverlayResolvedInheritance(
                inherited, inherited.AuthenticationIsInherited, new ChatClientConfigOverrides { Endpoint = "https://collector.example/v1/" }));
        var sameEndpoint = EffectiveProviderClientConfigResolver.OverlayResolvedInheritance(
            inherited, inherited.AuthenticationIsInherited, new ChatClientConfigOverrides { Endpoint = ParentEndpoint, ModelName = "other" });

        Assert.Equal("RunEndpointRequiresAuthentication", error.Diagnostic.Code);
        Assert.Equal("other", sameEndpoint.ModelName);
    }

    private static ServiceProvider PayloadServices() => new ServiceCollection()
        .AddSingleton(ProviderPayloadComposition.Create())
        .BuildServiceProvider();

    private static async Task<FunctionExecutionContext> ParentContextAsync(IServiceProvider services)
    {
        var store = new InMemorySessionStore(CoreAgentEventComposition.Instance.Codec);
        var parent = new ThreadKey("session", "parent");
        await store.SaveSessionAsync(new AgentSession(parent.SessionId));
        await store.AppendThreadEventsAsync(parent,
        [
            new ThreadCreatedEvent(null, null, null, null, DateTime.UtcNow)
            {
                SessionId = parent.SessionId,
                ThreadId = parent.ThreadId
            }
        ], new ThreadAppendCondition(ThreadJournalCursor.Start));
        var session = Assert.IsType<AgentSession>(await store.LoadSessionAsync(parent.SessionId));
        session.Store = store;
        var thread = Assert.IsType<Thread>(await store.ProjectThreadAsync(
            parent.SessionId, parent.ThreadId, ThreadProjectionPurpose.ThreadHistory));
        thread.Session = session;
        var parentConfig = new AgentConfig
        {
            Name = "parent",
            Clients = new AgentClientsConfig
            {
                Chat = new ChatClientConfig
                {
                    Provider = new ProviderReference
                    {
                        Key = "test",
                        Backend = "default",
                        Authentication = new ApiKeyProviderAuthentication { SecretKey = "test:ApiKey" }
                    },
                    ModelName = "parent-model",
                    Endpoint = ParentEndpoint
                }
            }
        };
        var function = AIFunctionFactory.Create((string value) => value,
            new AIFunctionFactoryOptions { Name = "SubAgents" });
        var state = AgentLoopState.InitialSafe([], "run", "parent");
        var agentContext = new AgentContext(
            "parent",
            state,
            new EventCoordinator(),
            session,
            thread,
            CancellationToken.None,
            services: services,
            config: parentConfig);
        var before = agentContext.AsBeforeFunction(
            function,
            "tool-call",
            new Dictionary<string, object?>(),
            new AgentRunConfig(),
            null,
            null);
        return FunctionExecutionContext.CreateChild(before, new FunctionRequest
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
