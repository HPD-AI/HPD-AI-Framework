#pragma warning disable MEAI001
using HPD.Agent.Middleware.Function;
using HPD.Agent.Permissions;
using HPD.Agent.Providers;
using HPD.Agent.Serialization;
using HPD.Agent.Tests.Infrastructure;
using HPD.Agent.ToolHarness.WebSearch;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.Core;

/// <summary>
/// Process-local parts live on the definition: copies keep them, runtime-built agents use them, and a
/// definition carrying them never leaves the process.
/// </summary>
public sealed class ProcessLocalDefinitionTests
{
    [Fact]
    public void With_CopiesTheDefinition_AndKeepsProcessLocalMembersByReference()
    {
        var parts = new Parts();
        var source = parts.CreateDefinition(chatOverride: ClientOverride<IChatClient>.Borrow(parts.Client, "test", "local", "test.chat"));
        source = source with { Collapsing = source.Collapsing with { NeverCollapse = source.Collapsing.NeverCollapse.Add("Kept") } };

        var copy = source with { Name = "copy" };

        // The family configurations are immutable records: the copy shares them, process-local parts and all.
        Assert.Same(source.Clients.Chat, copy.Clients.Chat);
        Assert.Same(source.Clients.Chat!.Override, copy.Clients.Chat!.Override);
        Assert.Equal(source.Clients.Chat.Middleware, copy.Clients.Chat.Middleware);
        Assert.Same(source.Clients.Chat.ConfigureOptions, copy.Clients.Chat.ConfigureOptions);
        Assert.Equal(source.Functions, copy.Functions);
        var sourceHarness = source.ToolHarnesses.Single(reference => reference.Instance is CounterHarness);
        var copiedHarness = copy.ToolHarnesses.Single(reference => reference.Instance is CounterHarness);
        Assert.Same(sourceHarness, copiedHarness);
        Assert.Same(sourceHarness.Instance, copiedHarness.Instance);
        Assert.Same(
            source.ToolHarnesses.Single(reference => reference.Instance is WebSearchTools).Instance,
            copy.ToolHarnesses.Single(reference => reference.Instance is WebSearchTools).Instance);
        Assert.Same(source.Resilience!.FunctionRetryStrategy, copy.Resilience!.FunctionRetryStrategy);
        Assert.Same(source.Resilience.ModelRetryStrategy, copy.Resilience.ModelRetryStrategy);
        Assert.Same(source.Privacy!.ExternalPIIDetector, copy.Privacy!.ExternalPIIDetector);
        Assert.Contains("Kept", copy.Collapsing.NeverCollapse);
        Assert.Equal(source.Permissions!.Overrides, copy.Permissions!.Overrides);
        Assert.Equal("worker", source.Name);
    }

    public static TheoryData<string, Func<AgentConfig, AgentConfig>> ProcessLocalMembers() => new()
    {
        { "clients.Chat.override", config => config.WithChatClientConfig(c => c with { Override = ClientOverride<IChatClient>.Borrow(new FakeChatClient()) }) },
        { "clients.Chat.middleware[0]", config => config.WithChatClientConfig(c => c with { Middleware = c.Middleware.Add(static (client, _) => client) }) },
        { "clients.Chat.configureOptions", config => config.WithChatClientConfig(c => c with { ConfigureOptions = static _ => { } }) },
        { "clients.TextToSpeech.middleware[0]", config => config.WithClientConfig<TextToSpeechClientConfig>(ProviderClientFamily.TextToSpeech, c => c with { Middleware = c.Middleware.Add(static (client, _) => client) }) },
        { "clients.Chat.provider.authentication", config => config.WithChatClientConfig(c => c with
            {
                Provider = new ProviderReference
                {
                    Key = "test",
                    Authentication = new ExplicitApiKeyProviderAuthentication { RuntimeRegistrationName = "runtime:opaque" }
                }
            }) },
        { "providerProfiles[0].clients.Chat.override", config => config with { ProviderProfiles = config.ProviderProfiles.Add(new AgentProviderBackendProfile
            {
                ProviderKey = "test",
                BackendKey = "local",
                Clients = new AgentClientsConfig
                {
                    Chat = new ChatClientConfig { Override = ClientOverride<IChatClient>.Borrow(new FakeChatClient()) }
                }
            }) }},
        { "functions[0]", config => config with { Functions = config.Functions.Add(NativeFunction(() => "native")) }},
        { "toolHarnesses[0].instance", config => config with { ToolHarnesses = config.ToolHarnesses.Add(new ToolHarnessReference { Name = nameof(CounterHarness), Instance = new CounterHarness() }) }},
        { "toolHarnesses[0].context", config => config with { ToolHarnesses = config.ToolHarnesses.Add(new ToolHarnessReference { Name = nameof(CounterHarness), Context = new OpaqueMetadata() }) }},
        { "toolHarnesses[0].dependencies[0]", config => config with { ToolHarnesses = config.ToolHarnesses.Add(new ToolHarnessReference
            {
                Name = nameof(CounterHarness),
                Dependencies = new Dictionary<Type, object> { [typeof(string)] = "dependency" }
            }) }},
        { "toolHarnesses[0].middlewareOverrides[0]", config => config with { ToolHarnesses = config.ToolHarnesses.Add(new ToolHarnessReference
            {
                Name = nameof(CounterHarness),
                MiddlewareOverrides = new Dictionary<Type, ToolHarnessMiddlewareFactory>
                {
                    [typeof(object)] = static _ => throw new NotSupportedException()
                }
            }) }},
        { "resilience.functionRetryStrategy", config => config with { Resilience = (config.Resilience ?? new()) with { FunctionRetryStrategy = static (_, _, _) => Task.FromResult<TimeSpan?>(null) } } },
        { "resilience.modelRetryStrategy", config => config with { Resilience = (config.Resilience ?? new()) with { ModelRetryStrategy = static (_, _, _) => Task.FromResult<TimeSpan?>(null) } } },
        { "privacy.externalPIIDetector", config => config with { Privacy = (config.Privacy ?? new()) with { ExternalPIIDetector = static (_, _) => Task.FromResult<IEnumerable<PIIMatch>>([]) } } },
        { "imageHandling.strategy", config => config with { ImageHandling = new HPD.Agent.Middleware.Image.ImageHandlingConfig { Strategy = new HPD.Agent.Middleware.Image.PassThroughImageStrategy() } }},
        { "compaction.forkCompaction.strategy.summarizer.override", config => config with { Compaction = new CompactionConfig
            {
                ForkCompaction = new CompactionSpecification
                {
                    Point = new CompactAtCurrentHead(),
                    Strategy = new SummarizingCompaction
                    {
                        Summarizer = new ChatClientConfig { Override = ClientOverride<IChatClient>.Borrow(new FakeChatClient()) }
                    }
                }
            } }}
    };

    [Theory]
    [MemberData(nameof(ProcessLocalMembers))]
    public void ToPortable_AndSerialization_RefuseAProcessLocalMember_NamingItsPath(string path, Func<AgentConfig, AgentConfig> set)
    {
        var config = new AgentConfig { Name = "local" };
        config = set(config);

        var portable = Assert.Throws<AgentRunConfigurationException>(() => config.ToPortable());
        var serialized = Assert.Throws<AgentRunConfigurationException>(() => HpdAgentConfigSerializer.Serialize(config));

        Assert.Equal("RuntimeOnlyProviderConfiguration", portable.Code);
        Assert.Equal(path, portable.Path);
        Assert.Equal("RuntimeOnlyProviderConfiguration", serialized.Code);
        Assert.Equal(path, serialized.Path);
    }

    [Fact]
    public void ToPortable_ReturnsADefinitionWithoutProcessLocalMembers_AsItIs()
    {
        var config = new AgentConfig
        {
            Name = "portable",
            Clients = new AgentClientsConfig { Chat = TestChatProviderComposition.Chat() },
            Resilience = new ResilienceConfig { Retry = new RetryPolicySection() }
        };

        var portable = config.ToPortable();

        Assert.Same(config, portable);
        Assert.Equal("test", portable.Clients.Chat!.Provider!.Key);
        Assert.NotNull(portable.Resilience!.Retry);
    }

    [Fact]
    public async Task ACodeDefinitionsProcessLocalParts_WorkForTheDefaultAgent()
    {
        var parts = new Parts();
        var definition = parts.CreateDefinition(chatOverride: null);
        var builder = definition.WithChatClient(parts.Client);
        var builderRuntime = new AgentRuntimeBuilder(TestChatProviderComposition.Create(new FakeChatClient())).WithEventComposition(TestEventApplication.Composition);

        await using var agent = await builderRuntime.AddAgent(builder.Name, builder).BuildAsync();
        var result = await agent.RunAsync("use the tools");

        parts.AssertUsedBy(await agent.GetAgentAsync(), result.Text);
    }

    [Fact]
    public async Task ACodeDefinitionsProcessLocalParts_WorkForAnAgentTheRuntimeBuilds()
    {
        // The definition is written first: the runtime's composition is captured when it is built, so the harnesses
        // the definition's methods load are part of it.
        var parts = new Parts();
        var definition = parts.CreateDefinition(chatOverride: null)
            .WithChatClient(parts.Client);
        var rootClient = new FakeChatClient();
        await using var root = await new AgentRuntimeBuilder(TestChatProviderComposition.Create(rootClient))
            .WithEventComposition(TestEventApplication.Composition)
            .AddAgent("root", new AgentConfig { Name = "root", Clients = new AgentClientsConfig { Chat = TestChatProviderComposition.Chat() } })
            .BuildAsync();
        root.Catalog.RegisterCode("worker", definition, "test");

        var result = await root.RunAsync("use the tools", agentId: "worker");
        var worker = await root.Catalog.GetOrBuildAsync("worker", CancellationToken.None);

        Assert.NotSame(root, worker);
        Assert.NotSame(definition, worker.Config);
        Assert.Empty(rootClient.CapturedRequests);
        parts.AssertUsedBy(worker, result.Text);
    }

    [Fact]
    public async Task StoringACodeDefinitionWithProcessLocalParts_Throws()
    {
        await using var agent = await new AgentRuntimeBuilder(TestChatProviderComposition.Create(new FakeChatClient()))
            .WithEventComposition(TestEventApplication.Composition)
            .AddAgent("root", new AgentConfig { Name = "root", Clients = new AgentClientsConfig { Chat = TestChatProviderComposition.Chat() } })
            .BuildAsync();
        var definition = new AgentConfig { Name = "worker" }
            .UseChatClientMiddleware(static (client, _) => client);

        var error = await Assert.ThrowsAsync<AgentDefinitionProcessLocalException>(() =>
            agent.Agents.CreateAsync("worker", definition));

        Assert.Equal(["clients.Chat.middleware[0]"], error.Paths);
        Assert.Null(await agent.Agents.GetAsync("worker"));
    }

    [Fact]
    public async Task ReadingACodeDefinition_ReturnsItsPortablePart()
    {
        var parts = new Parts();
        await using var agent = await new AgentRuntimeBuilder()
            .WithEventComposition(TestEventApplication.Composition)
            .AddAgent("HPD-Agent", parts.CreateDefinition(chatOverride: null)
                .WithChatClient(parts.Client))
            .BuildAsync();

        var definition = (await agent.Agents.GetAsync((await agent.GetAgentAsync()).AgentId))!;

        Assert.Empty(AgentConfigCopies.ProcessLocalParts(definition.Config));
        Assert.NotEmpty(definition.ProcessLocal);
        Assert.NotNull(HpdAgentConfigSerializer.Serialize(definition.Config));
        Assert.NotNull((await agent.GetAgentAsync()).Config!.Clients.Chat!.Override);
    }

    [Fact]
    public async Task RetryAndPII_ConfiguredForOneAgent_DoNotRunForAnother()
    {
        var client = new FakeChatClient();
        client.EnqueueTextResponse("planned");
        var agentStore = new InMemoryAgentStore();
        await agentStore.SaveAsync(new StoredAgent
        {
            Id = "planner",
            Config = new AgentConfig { Name = "Planner", Clients = new AgentClientsConfig { Chat = TestChatProviderComposition.Chat() } }
        });
        await using var root = await new AgentRuntimeBuilder(TestChatProviderComposition.Create(client))
            .WithEventComposition(TestEventApplication.Composition)
            .WithAgentStore(agentStore)
            .AddAgent("root", new AgentConfig { Name = "root", Clients = new AgentClientsConfig { Chat = TestChatProviderComposition.Chat() } }
                .WithRetry()
                .WithPIIProtection()
                .WithCircuitBreaker()
                .WithFunctionTimeout(TimeSpan.FromSeconds(5)))
            .BuildAsync();

        await root.RunAsync("plan", agentId: "planner");
        var planner = await root.Catalog.GetOrBuildAsync("planner", CancellationToken.None);

        Assert.Single((await root.GetAgentAsync()).Middlewares.OfType<RetryMiddleware>());
        Assert.Single((await root.GetAgentAsync()).Middlewares.OfType<PIIMiddleware>());
        Assert.Empty(planner.Middlewares.OfType<RetryMiddleware>());
        Assert.Empty(planner.Middlewares.OfType<PIIMiddleware>());
        Assert.Empty(planner.Middlewares.OfType<CircuitBreakerMiddleware>());
        Assert.Empty(planner.Middlewares.OfType<FunctionTimeoutMiddleware>());
    }

    [Fact]
    public async Task AStoredAgentWhoseDefinitionHasRetryAndPII_GetsTheirMiddleware()
    {
        var client = new FakeChatClient();
        client.EnqueueTextResponse("planned");
        await using var root = await new AgentRuntimeBuilder(TestChatProviderComposition.Create(client))
            .WithEventComposition(TestEventApplication.Composition)
            .AddAgent("root", new AgentConfig { Name = "root", Clients = new AgentClientsConfig { Chat = TestChatProviderComposition.Chat() } })
            .BuildAsync();
        await root.Agents.CreateAsync("planner", new AgentConfig
        {
            Name = "Planner",
            Clients = new AgentClientsConfig { Chat = TestChatProviderComposition.Chat() },
            Resilience = new ResilienceConfig { Retry = new RetryPolicySection(), FunctionTimeout = TimeSpan.FromSeconds(5) },
            Privacy = new PrivacyConfig { PII = new PIIProtectionPolicy() }
        });

        await root.RunAsync("plan", agentId: "planner");
        var planner = await root.Catalog.GetOrBuildAsync("planner", CancellationToken.None);

        Assert.Empty((await root.GetAgentAsync()).Middlewares.OfType<RetryMiddleware>());
        Assert.Single(planner.Middlewares.OfType<RetryMiddleware>());
        Assert.Single(planner.Middlewares.OfType<FunctionTimeoutMiddleware>());
        Assert.IsType<PIIMiddleware>(planner.Middlewares[0]);
    }

    [Fact]
    public async Task PermissionOverrides_OfOneAgent_DoNotApplyToAnother()
    {
        var sensitive = NativeFunction(() => "done", "Sensitive");
        var agentStore = new InMemoryAgentStore();
        await agentStore.SaveAsync(new StoredAgent
        {
            Id = "planner",
            Config = new AgentConfig { Name = "Planner", Clients = new AgentClientsConfig { Chat = TestChatProviderComposition.Chat() } }
        });
        var builder = new AgentConfig { Name = "root", Clients = new AgentClientsConfig { Chat = TestChatProviderComposition.Chat() } }.WithNativeFunction(sensitive).RequirePermissionFor("Sensitive");
        var builderRuntime = new AgentRuntimeBuilder(TestChatProviderComposition.Create(new FakeChatClient())).WithEventComposition(TestEventApplication.Composition).WithAgentStore(agentStore).WithPermissions();
        await using var root = await builderRuntime.AddAgent(builder.Name, builder).BuildAsync();
        var planner = await root.Catalog.GetOrBuildAsync("planner", CancellationToken.None);
        var permissions = (await root.GetAgentAsync()).Middlewares.OfType<PermissionMiddleware>().Single();

        Assert.Same(permissions, planner.Middlewares.OfType<PermissionMiddleware>().Single());
        Assert.NotNull(permissions.ResolveFunction(sensitive, null, new AgentRunConfig(), (await root.GetAgentAsync()).Config).Permission);
        Assert.Null(permissions.ResolveFunction(sensitive, null, new AgentRunConfig(), planner.Config).Permission);
        Assert.Null(planner.Config!.Permissions);
    }

    [Fact]
    public void PermissionOverrides_RoundTripThroughSerialization()
    {
        var config = new AgentConfig { Name = "permissions" }
            .RequirePermissionFor("Delete")
            .DisablePermissionFor("Read")
            .RequirePermissionFor("Write")
            .ClearPermissionOverride("Write");
        config = config with { Permissions = config.Permissions!.With(new PermissionOverrideSelector("Portfolio", "submit", "function/Portfolio/action/submit"), true) };

        var json = HpdAgentConfigSerializer.Serialize(config);
        var restored = HpdAgentConfigSerializer.Deserialize(json)!;

        Assert.Contains("\"permissions\"", json, StringComparison.Ordinal);
        Assert.Equal(config.Permissions.Overrides.ToArray(), restored.Permissions!.Overrides.ToArray());
        Assert.Equal(3, restored.Permissions.Overrides.Length);
        Assert.Equal(
            true,
            PermissionOverrideRegistry.Resolve(restored.Permissions.Overrides, new PermissionOverrideSelector("Delete", null, "function/Delete")));
        Assert.Equal(
            false,
            PermissionOverrideRegistry.Resolve(restored.Permissions.Overrides, new PermissionOverrideSelector("Read", null, "function/Read")));
        Assert.Null(PermissionOverrideRegistry.Resolve(restored.Permissions.Overrides, new PermissionOverrideSelector("Write", null, "function/Write")));
    }

    [Fact]
    public async Task PermissionOverride_ForAFunctionTheAgentLacks_FailsTheBuild()
    {
        var error = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await new AgentRuntimeBuilder()
                .WithEventComposition(TestEventApplication.Composition)
                .AddAgent("permissions", new AgentConfig { Name = "permissions" }
                    .WithChatClient(new FakeChatClient())
                    .RequirePermissionFor("Missing"))
                .BuildWithDefaultAgentAsync());

        Assert.Contains("PermissionSelectorUnknown", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AClientGivenToWithChatClient_IsDisposedOnce_WhenNeverUsed()
    {
        var client = new DisposalCountingChatClient();
        var agent = await new AgentRuntimeBuilder()
            .WithEventComposition(TestEventApplication.Composition)
            .AddAgent("owner", new AgentConfig { Name = "owner" }
                .WithChatClient(client))
            .BuildAsync();

        await agent.DisposeAsync();

        Assert.Equal(1, client.DisposeCount);
    }

    [Fact]
    public async Task AClientGivenToWithChatClient_IsDisposedOnce_WhenSharedByAgentsTheRuntimeBuilt()
    {
        var client = new DisposalCountingChatClient();
        client.Inner.EnqueueTextResponse("from the default agent");
        client.Inner.EnqueueTextResponse("from the copy");
        var agent = await new AgentRuntimeBuilder()
            .WithEventComposition(TestEventApplication.Composition)
            .AddAgent("owner", new AgentConfig { Name = "owner" }
                .WithChatClient(client))
            .BuildAsync();
        // A copy of the definition, as the runtime registers a code subagent that runs the parent definition.
        agent.Catalog.RegisterCode("copy", (await agent.GetAgentAsync()).Config!, "test");

        var first = await agent.RunAsync("hello");
        var second = await agent.RunAsync("hello", agentId: "copy");
        Assert.Equal(0, client.DisposeCount);
        await agent.DisposeAsync();

        Assert.Equal("from the default agent", first.Text);
        Assert.Equal("from the copy", second.Text);
        Assert.Equal(1, client.DisposeCount);
    }

    [Fact]
    public void WebSearchConnectors_LiveOnTheHarnessReference()
    {
        var builder = new AgentConfig().WithTavilyWebSearch(tavily => tavily.WithApiKeySecret("Tavily:TestKey")).WithDefaultWebSearchProvider("tavily");

        var reference = Assert.Single(builder.ToolHarnesses, static reference => reference.Instance is WebSearchTools);
        var context = Assert.IsType<WebSearchContext>(reference.Context);
        Assert.True(context.HasTavilyProvider);
        Assert.Equal("tavily", context.DefaultProvider);
        Assert.Throws<InvalidOperationException>(() =>
            builder.WithTavilyWebSearch(tavily => tavily.WithApiKeySecret("Tavily:OtherKey")));
        Assert.Throws<InvalidOperationException>(() => new AgentConfig().WithDefaultWebSearchProvider("tavily"));
    }

    private static HPDAIFunctionFactory.HPDAIFunction NativeFunction(Func<string> body, string name = "Native") =>
        (HPDAIFunctionFactory.HPDAIFunction)HPDAIFunctionFactory.Import(
            AIFunctionFactory.Create(body, name),
            explicitlyUngoverned: true);

    /// <summary>One of each kind of process-local part, with probes that record their use.</summary>
    private sealed class Parts
    {
        public FakeChatClient Client { get; } = new();
        public CounterHarness Harness { get; } = new();
        public int MiddlewareCalls;
        public int OptionsCalls;
        public int NativeCalls;
        public Func<Exception, int, CancellationToken, Task<TimeSpan?>> RetryStrategy { get; } =
            static (_, _, _) => Task.FromResult<TimeSpan?>(null);
        public Func<string, CancellationToken, Task<IEnumerable<PIIMatch>>> PIIDetector { get; } =
            static (_, _) => Task.FromResult<IEnumerable<PIIMatch>>([]);

        public AgentConfig CreateDefinition(ClientOverride<IChatClient>? chatOverride)
        {
            Client.EnqueueToolCalls(
                ("Native", "call-native", new Dictionary<string, object?>()),
                (nameof(CounterHarness.CountCall), "call-harness", new Dictionary<string, object?>()));
            Client.EnqueueTextResponse("tools used");
            var builder = new AgentConfig
                {
                    Name = "worker",
                    MaxAgenticIterations = 5,
                    Resilience = new ResilienceConfig { Retry = new RetryPolicySection(), TotalErrors = new TotalErrorPolicy() },
                    Privacy = new PrivacyConfig { PII = new PIIProtectionPolicy() }
                }.UseChatClientMiddleware((client, _) => new CountingChatClient(client, () => Interlocked.Increment(ref MiddlewareCalls))).WithOptionsConfiguration(_ => Interlocked.Increment(ref OptionsCalls)).WithNativeFunction(NativeFunction(() =>
                {
                    Interlocked.Increment(ref NativeCalls);
                    return "native";
                })).WithToolHarness(Harness).WithFunctionRetryStrategy(RetryStrategy).WithModelRetryStrategy(RetryStrategy).WithExternalPIIDetector(PIIDetector).WithTavilyWebSearch(tavily => tavily.WithApiKeySecret("Tavily:TestKey")).RequirePermissionFor("Native");
            builder = builder.ClearPermissionOverride("Native");
            builder = builder.DisablePermissionFor("Native");
            if (chatOverride is not null)
                builder = builder.WithChatClientConfig(c => c with { Override = chatOverride });
            return builder;
        }

        public void AssertUsedBy(Agent agent, string? text)
        {
            Assert.Equal("tools used", text);
            Assert.Equal(2, Client.CapturedRequests.Count);
            Assert.Equal(2, MiddlewareCalls);
            Assert.Equal(2, OptionsCalls);
            Assert.Equal(1, NativeCalls);
            Assert.Equal(1, Harness.Calls);
            var retry = Assert.Single(agent.Middlewares.OfType<RetryMiddleware>());
            Assert.Same(RetryStrategy, retry.FunctionCustomRetryStrategy);
            Assert.Same(RetryStrategy, retry.ModelCustomRetryStrategy);
            Assert.Single(agent.Middlewares.OfType<TotalErrorThresholdMiddleware>());
            Assert.Same(PIIDetector, Assert.Single(agent.Middlewares.OfType<PIIMiddleware>()).ExternalDetector);
            Assert.Contains(agent.DefaultOptions!.Tools!, static tool => tool.Name == "WebSearch");
        }
    }

    private sealed class CountingChatClient(IChatClient inner, Action onCall) : DelegatingChatClient(inner)
    {
        public override IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            onCall();
            return base.GetStreamingResponseAsync(messages, options, cancellationToken);
        }
    }

    private sealed class DisposalCountingChatClient : DelegatingChatClient
    {
        public DisposalCountingChatClient() : base(new FakeChatClient()) { }

        public FakeChatClient Inner => (FakeChatClient)InnerClient;

        public int DisposeCount;

        protected override void Dispose(bool disposing)
        {
            if (disposing)
                Interlocked.Increment(ref DisposeCount);
            base.Dispose(disposing);
        }
    }

    private sealed class OpaqueMetadata : IToolMetadata
    {
        public T? GetProperty<T>(string propertyName, T? defaultValue = default) => defaultValue;
        public bool HasProperty(string propertyName) => false;
        public IEnumerable<string> GetPropertyNames() => [];
    }
}

/// <summary>A harness supplied as an instance; it counts its calls.</summary>
public sealed class CounterHarness
{
    public int Calls;

    [AIFunction]
    [AIDescription("Counts one call.")]
    public string CountCall()
    {
        Interlocked.Increment(ref Calls);
        return "counted";
    }
}
