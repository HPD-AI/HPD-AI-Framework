using HPD.Agent.Goals;
using HPD.Agent.Middleware;
using HPD.Agent.Middleware.Function;
using HPD.Agent.Planning;
using HPD.Agent.Providers;
using HPD.Agent.Tests.Infrastructure;
using HPD.Agent.Validation;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.Core;

/// <summary>
/// The runtime runs agents; an agent is a definition. Code agents are registered on the runtime builder and live in
/// memory, read-only; stored agents live in the agent store; both run through the same runtime.
/// </summary>
public sealed class AgentRuntimeTests
{
    [Fact]
    public async Task TwoCodeAgentsAndAStoredAgent_RunInOneThread()
    {
        var client = new FakeChatClient();
        client.EnqueueTextResponse("from the reviewer");
        client.EnqueueTextResponse("from the planner");
        client.EnqueueTextResponse("from the writer");
        var agentStore = new InMemoryAgentStore();
        await agentStore.SaveAsync(new StoredAgent { Id = "writer", Config = Definition("Writer") });
        await using var runtime = await Runtime(client, agentStore)
            .AddAgent("reviewer", Definition("Reviewer"), isDefault: true)
            .AddAgent("planner", Definition("Planner"))
            .BuildAsync();
        var first = (await runtime.CreateSessionAsync()).Key;
        var sessionId = first.SessionId;

        var reviewed = await runtime.RunAsync("Review the change.", sessionId, first.ThreadId);
        var planned = await runtime.RunAsync("Plan the release.", sessionId, first.ThreadId, agentId: "planner");
        var written = await runtime.RunAsync("Write the notes.", sessionId, first.ThreadId, agentId: "writer");

        Assert.Equal("from the reviewer", reviewed.Text);
        Assert.Equal("from the planner", planned.Text);
        Assert.Equal("from the writer", written.Text);
        var executions = await runtime.Executions.ListAsync(first);
        Assert.Equal(["reviewer", "planner", "writer"], executions!.Select(static execution => execution.AgentId));
        var thread = await runtime.SessionStore.ProjectThreadAsync(sessionId, first.ThreadId, ThreadProjectionPurpose.ThreadHistory);
        Assert.Equal(6, thread!.Messages.Count);
    }

    [Fact]
    public async Task CodeAgents_NeverReachTheAgentStore()
    {
        var client = new FakeChatClient();
        client.EnqueueTextResponse("reviewed");
        client.EnqueueTextResponse("planned");
        var agentStore = new InMemoryAgentStore();
        await agentStore.SaveAsync(new StoredAgent { Id = "writer", Config = Definition("Writer") });
        await using var runtime = await Runtime(client, agentStore)
            .AddAgent("reviewer", Definition("Reviewer"), isDefault: true)
            .AddAgent("planner", Definition("Planner"))
            .BuildAsync();

        await runtime.RunAsync("Review.");
        await runtime.RunAsync("Plan.", agentId: "planner");

        Assert.Equal(["writer"], await agentStore.ListIdsAsync());
        var definitions = await runtime.Agents.ListAsync();
        Assert.Equal(
            [("reviewer", AgentDefinitionSource.Code), ("planner", AgentDefinitionSource.Code), ("writer", AgentDefinitionSource.Stored)],
            definitions.Select(static definition => (definition.Id, definition.Source)));
        Assert.True(definitions[0].IsDefault);
        Assert.All(definitions.Take(2), definition => Assert.Equal(AgentRuntimeCatalog.RuntimeOwner, definition.Owner));
    }

    [Fact]
    public async Task CodeAgentIds_CannotBeCreatedUpdatedOrDeleted()
    {
        await using var runtime = await Runtime(new FakeChatClient())
            .AddAgent("reviewer", Definition("Reviewer"))
            .BuildAsync();

        var created = await Assert.ThrowsAsync<AgentDefinitionReadOnlyException>(
            () => runtime.Agents.CreateAsync("reviewer", Definition("Impostor")));
        Assert.Equal("reviewer", created.AgentId);
        Assert.Equal(AgentRuntimeCatalog.RuntimeOwner, created.Owner);
        await Assert.ThrowsAsync<AgentDefinitionReadOnlyException>(
            () => runtime.Agents.UpdateAsync("reviewer", Definition("Impostor")));
        await Assert.ThrowsAsync<AgentDefinitionReadOnlyException>(
            () => runtime.Agents.DeleteAsync("reviewer"));
    }

    [Fact]
    public async Task RetryConfiguredOnOneAgent_DoesNotRunForAnother()
    {
        await using var runtime = await Runtime(new FakeChatClient())
            .AddAgent("careful", Definition("Careful").WithRetry(retry => retry with { FunctionRetries = retry.FunctionRetries with { MaxRetries = 2 } }), isDefault: true)
            .AddAgent("plain", Definition("Plain"))
            .BuildAsync();

        var careful = await runtime.GetAgentAsync("careful");
        var plain = await runtime.GetAgentAsync("plain");

        Assert.Single(careful.Middlewares.OfType<RetryMiddleware>());
        Assert.Empty(plain.Middlewares.OfType<RetryMiddleware>());
    }

    [Fact]
    public async Task StoredAgent_GetsTheSamePartsAsACodeAgentWithTheSameDefinition()
    {
        var definition = Definition("Organizer")
            .WithGoals()
            .WithPlanMode()
            .WithRetry(retry => retry with { FunctionRetries = retry.FunctionRetries with { MaxRetries = 2 } });
        await using var runtime = await Runtime(new FakeChatClient())
            .AddAgent("code", definition)
            .BuildAsync();
        await runtime.Agents.CreateAsync("stored", definition.ToPortable());

        var code = await runtime.GetAgentAsync("code");
        var stored = await runtime.GetAgentAsync("stored");

        Assert.Equal(MiddlewareTypes(code), MiddlewareTypes(stored));
        Assert.Contains(typeof(RetryMiddleware), MiddlewareTypes(stored));
        Assert.Contains(typeof(HPD.Agent.Goals.GoalMiddleware), MiddlewareTypes(stored));
        Assert.Contains(typeof(HPD.Agent.Planning.AgentPlanAgentMiddleware), MiddlewareTypes(stored));
        var codeHarnesses = (await runtime.InspectCapabilitiesAsync("code")).Harnesses.Select(static harness => harness.Name);
        var storedHarnesses = (await runtime.InspectCapabilitiesAsync("stored")).Harnesses.Select(static harness => harness.Name);
        Assert.Equal(codeHarnesses, storedHarnesses);
    }

    [Fact]
    public async Task BuildAsync_BuildsNoAgent_TheDefaultAgentIsBuiltOnFirstRun()
    {
        var client = new FakeChatClient();
        client.EnqueueTextResponse("hello");
        await using var runtime = await Runtime(client)
            .AddAgent("reviewer", Definition("Reviewer"), isDefault: true)
            .AddAgent("planner", Definition("Planner"))
            .BuildAsync();

        Assert.Empty(runtime.Catalog.LiveAgents);

        await runtime.RunAsync("Hi.");

        var built = Assert.Single(runtime.Catalog.LiveAgents);
        Assert.Equal("reviewer", built.AgentId);
        Assert.False(runtime.Catalog.IsBuilt("planner"));
    }

    [Fact]
    public async Task InvalidCodeDefinition_FailsAtBuildAsync()
    {
        var invalid = Definition("Unbounded");
        invalid = invalid with { MaxAgenticIterations = 500 };

        var builder = Runtime(new FakeChatClient())
            .WithDefinitionValidationLimits(new AgentConfigValidationLimits { MaximumAgenticIterations = 10 })
            .AddAgent("unbounded", invalid);

        await Assert.ThrowsAsync<ValidationException>(() => builder.BuildAsync());
    }

    [Fact]
    public async Task DefaultAgent_OneAgentIsTheDefault_SeveralNeedExactlyOneMarked()
    {
        await using (var single = await Runtime(new FakeChatClient()).AddAgent("only", Definition("Only")).BuildAsync())
            Assert.Equal("only", single.DefaultAgentId);

        await using (var none = await Runtime(new FakeChatClient()).BuildAsync())
        {
            Assert.Null(none.DefaultAgentId);
            await Assert.ThrowsAsync<NoDefaultAgentException>(() => none.RunAsync("Hi."));
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() => Runtime(new FakeChatClient())
            .AddAgent("a", Definition("A"))
            .AddAgent("b", Definition("B"))
            .BuildAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => Runtime(new FakeChatClient())
            .AddAgent("a", Definition("A"), isDefault: true)
            .AddAgent("b", Definition("B"), isDefault: true)
            .BuildAsync());
        Assert.Throws<InvalidOperationException>(() => Runtime(new FakeChatClient())
            .AddAgent("a", Definition("A"))
            .AddAgent("a", Definition("A again")));
    }

    [Fact]
    public async Task LiteralApiKey_OnADefinition_IsRegisteredInTheRuntimeSecrets_AndCannotBeStored()
    {
        var client = new FakeChatClient();
        client.EnqueueTextResponse("authenticated");
        var definition = Definition("Keyed").WithProvider("test", "test-model", "sk-literal-key".AsSpan());
        definition = definition.WithChatClientConfig(c => c with { Override = ClientOverride<IChatClient>.Borrow(client, "test", "local", "test.chat") });
        var authentication = Assert.IsType<ExplicitApiKeyProviderAuthentication>(definition.Clients.Chat.Provider!.Authentication);

        var portable = Assert.Throws<AgentRunConfigurationException>(() => definition.ToPortable());
        Assert.Equal("clients.Chat.provider.authentication", portable.Path);

        var runtime = await Runtime(client)
            .AddAgent("keyed", definition)
            .BuildAsync();
        try
        {
            var result = await runtime.RunAsync("Hi.");
            Assert.Equal("authenticated", result.Text);

            await using (var secret = runtime.SecretRegistry.Acquire(authentication.RuntimeRegistrationName))
                Assert.Equal("sk-literal-key", new string(secret.Value.Span));
            var refused = await Assert.ThrowsAsync<AgentDefinitionProcessLocalException>(
                () => runtime.Agents.CreateAsync("stored-keyed", definition));
            Assert.Contains("clients.Chat.provider.authentication", refused.Paths);
        }
        finally
        {
            await runtime.DisposeAsync();
        }

        // The runtime clears its copy of the key when it is disposed.
        Assert.Throws<ObjectDisposedException>(() => runtime.SecretRegistry.Acquire(authentication.RuntimeRegistrationName));
    }

    [Fact]
    public async Task StoresRegisteredInServices_AreTheRuntimesStores_UnlessTheBuilderNamesOne()
    {
        var sessionStore = new InMemorySessionStore(TestEventApplication.Codec);
        var agentStore = new InMemoryAgentStore();
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton<ISessionStore>(services, sessionStore);
        Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddSingleton<IAgentStore>(services, agentStore);
        await using var provider = Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(services);

        await using (var fromServices = await Runtime(new FakeChatClient())
            .WithServiceProvider(provider)
            .AddAgent("reviewer", Definition("Reviewer"))
            .BuildAsync())
        {
            Assert.Same(sessionStore, fromServices.SessionStore);
            await fromServices.Agents.CreateAsync("planner", Definition("Planner"));
            Assert.NotNull(await agentStore.LoadAsync("planner"));
        }

        var named = new InMemorySessionStore(TestEventApplication.Codec);
        await using var fromBuilder = await Runtime(new FakeChatClient())
            .WithServiceProvider(provider)
            .WithSessionStore(named)
            .AddAgent("reviewer", Definition("Reviewer"))
            .BuildAsync();
        Assert.Same(named, fromBuilder.SessionStore);
    }

    private static AgentRuntimeBuilder Runtime(IChatClient client, IAgentStore? agentStore = null)
    {
        var builder = new AgentRuntimeBuilder(TestChatProviderComposition.Create(client))
            .WithEventComposition(TestEventApplication.Composition);
        return agentStore is null ? builder : builder.WithAgentStore(agentStore);
    }

    private static AgentConfig Definition(string name) => new()
    {
        Name = name,
        MaxAgenticIterations = 5,
        Clients = new AgentClientsConfig { Chat = TestChatProviderComposition.Chat() }
    };

    private static Type[] MiddlewareTypes(Agent agent) =>
        agent.Middlewares.Select(static middleware => middleware.GetType()).ToArray();
}
