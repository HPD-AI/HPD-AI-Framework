#pragma warning disable MEAI001
using System.Reflection;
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
    public void Clone_CopiesDataDeeply_AndKeepsProcessLocalMembersByReference()
    {
        var parts = new Parts();
        var source = parts.CreateDefinition(chatOverride: ClientOverride<IChatClient>.Borrow(parts.Client, "test", "local", "test.chat"));
        source.Collapsing.NeverCollapse.Add("Kept");

        var copy = source.Clone();

        Assert.NotSame(source.Clients.Chat, copy.Clients.Chat);
        Assert.Same(source.Clients.Chat!.Override, copy.Clients.Chat!.Override);
        Assert.Equal(source.Clients.Chat.Middleware, copy.Clients.Chat.Middleware);
        Assert.NotSame(source.Clients.Chat.Middleware, copy.Clients.Chat.Middleware);
        Assert.Same(source.Clients.Chat.ConfigureOptions, copy.Clients.Chat.ConfigureOptions);
        Assert.Equal(source.Functions, copy.Functions);
        Assert.NotSame(source.Functions, copy.Functions);
        var sourceHarness = source.ToolHarnesses.Single(reference => reference.Instance is CounterHarness);
        var copiedHarness = copy.ToolHarnesses.Single(reference => reference.Instance is CounterHarness);
        Assert.NotSame(sourceHarness, copiedHarness);
        Assert.Same(sourceHarness.Instance, copiedHarness.Instance);
        Assert.Same(
            source.ToolHarnesses.Single(reference => reference.Instance is WebSearchTools).Instance,
            copy.ToolHarnesses.Single(reference => reference.Instance is WebSearchTools).Instance);
        Assert.Same(source.Resilience!.FunctionRetryStrategy, copy.Resilience!.FunctionRetryStrategy);
        Assert.Same(source.Resilience.ModelRetryStrategy, copy.Resilience.ModelRetryStrategy);
        Assert.Same(source.Resilience.ErrorDetector, copy.Resilience.ErrorDetector);
        Assert.Same(source.Privacy!.ExternalPIIDetector, copy.Privacy!.ExternalPIIDetector);
        Assert.NotSame(source.Collapsing, copy.Collapsing);
        Assert.Contains("Kept", copy.Collapsing.NeverCollapse);
        Assert.Equal(source.Permissions!.Overrides, copy.Permissions!.Overrides);
        Assert.NotSame(source.Permissions.Overrides, copy.Permissions.Overrides);
    }

    public static TheoryData<string, Action<AgentConfig>> ProcessLocalMembers() => new()
    {
        { "clients.Chat.override", config => config.EnsureChatClientConfig().Override = ClientOverride<IChatClient>.Borrow(new FakeChatClient()) },
        { "clients.Chat.middleware", config => config.EnsureChatClientConfig().Middleware.Add(static (client, _) => client) },
        { "clients.Chat.configureOptions", config => config.EnsureChatClientConfig().ConfigureOptions = static _ => { } },
        { "clients.TextToSpeech.middleware", config => ((TextToSpeechClientConfig)config.EnsureClientConfig(ProviderClientFamily.TextToSpeech)).Middleware.Add(static (client, _) => client) },
        { "clients.Chat.provider.authentication", config => config.EnsureChatClientConfig().Provider = new ProviderReference
            {
                Key = "test",
                Authentication = new ExplicitApiKeyProviderAuthentication { RuntimeRegistrationName = "runtime:opaque" }
            } },
        { "providerProfiles[0].clients.Chat.override", config => config.ProviderProfiles.Add(new AgentProviderBackendProfile
            {
                ProviderKey = "test",
                BackendKey = "local",
                Clients = new AgentClientsConfig
                {
                    Chat = new ChatClientConfig { Override = ClientOverride<IChatClient>.Borrow(new FakeChatClient()) }
                }
            }) },
        { "functions", config => config.Functions.Add(NativeFunction(() => "native")) },
        { "toolHarnesses[0].instance", config => config.ToolHarnesses.Add(new ToolHarnessReference { Name = nameof(CounterHarness), Instance = new CounterHarness() }) },
        { "toolHarnesses[0].context", config => config.ToolHarnesses.Add(new ToolHarnessReference { Name = nameof(CounterHarness), Context = new OpaqueMetadata() }) },
        { "toolHarnesses[0].dependencies", config => config.ToolHarnesses.Add(new ToolHarnessReference
            {
                Name = nameof(CounterHarness),
                Dependencies = new Dictionary<Type, object> { [typeof(string)] = "dependency" }
            }) },
        { "toolHarnesses[0].middlewareOverrides", config => config.ToolHarnesses.Add(new ToolHarnessReference
            {
                Name = nameof(CounterHarness),
                MiddlewareOverrides = new Dictionary<Type, ToolHarnessMiddlewareFactory>
                {
                    [typeof(object)] = static _ => throw new NotSupportedException()
                }
            }) },
        { "resilience.functionRetryStrategy", config => (config.Resilience ??= new()).FunctionRetryStrategy = static (_, _, _) => Task.FromResult<TimeSpan?>(null) },
        { "resilience.modelRetryStrategy", config => (config.Resilience ??= new()).ModelRetryStrategy = static (_, _, _) => Task.FromResult<TimeSpan?>(null) },
        { "resilience.errorDetector", config => (config.Resilience ??= new()).ErrorDetector = static _ => true },
        { "privacy.externalPIIDetector", config => (config.Privacy ??= new()).ExternalPIIDetector = static (_, _) => Task.FromResult<IEnumerable<PIIMatch>>([]) },
        { "imageHandling.strategy", config => config.ImageHandling = new HPD.Agent.Middleware.Image.ImageHandlingConfig { Strategy = new HPD.Agent.Middleware.Image.PassThroughImageStrategy() } },
        { "compaction.forkCompaction.strategy.summarizer.override", config => config.Compaction = new CompactionConfig
            {
                ForkCompaction = new CompactionSpecification
                {
                    Point = new CompactAtCurrentHead(),
                    Strategy = new SummarizingCompaction
                    {
                        Summarizer = new ChatClientConfig { Override = ClientOverride<IChatClient>.Borrow(new FakeChatClient()) }
                    }
                }
            } }
    };

    [Theory]
    [MemberData(nameof(ProcessLocalMembers))]
    public void ToPortable_AndSerialization_RefuseAProcessLocalMember_NamingItsPath(string path, Action<AgentConfig> set)
    {
        var config = new AgentConfig { Name = "local" };
        set(config);

        var portable = Assert.Throws<AgentRunConfigurationException>(() => config.ToPortable());
        var serialized = Assert.Throws<AgentRunConfigurationException>(() => HpdAgentConfigSerializer.Serialize(config));

        Assert.Equal("RuntimeOnlyProviderConfiguration", portable.Code);
        Assert.Equal(path, portable.Path);
        Assert.Equal("RuntimeOnlyProviderConfiguration", serialized.Code);
        Assert.Equal(path, serialized.Path);
    }

    [Fact]
    public void ToPortable_CopiesADefinitionWithoutProcessLocalMembers()
    {
        var config = new AgentConfig
        {
            Name = "portable",
            Clients = new AgentClientsConfig { Chat = TestChatProviderComposition.Chat() },
            Resilience = new ResilienceConfig { Retry = new RetryPolicySection() }
        };

        var portable = config.ToPortable();

        Assert.NotSame(config, portable);
        Assert.Equal("test", portable.Clients.Chat!.Provider!.Key);
        Assert.NotNull(portable.Resilience!.Retry);
    }

    /// <summary>
    /// Every member marked [ProcessLocal] that is reachable from AgentConfig is visited by the copy and
    /// refusal walker: setting it makes the definition non-portable.
    /// </summary>
    [Fact]
    public void EveryProcessLocalMember_IsCoveredByTheRefusal()
    {
        var marked = new SortedSet<string>(StringComparer.Ordinal);
        var visited = new HashSet<Type>();
        void Visit(Type type)
        {
            if (!visited.Add(type) || type.Assembly != typeof(AgentConfig).Assembly)
                return;
            foreach (var derived in typeof(AgentConfig).Assembly.GetTypes().Where(candidate =>
                         candidate != type && type.IsAssignableFrom(candidate) && !candidate.IsInterface))
                Visit(derived);
            foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (property.GetCustomAttribute<ProcessLocalAttribute>() is not null)
                {
                    marked.Add($"{property.DeclaringType!.Name}.{property.Name}");
                    continue;
                }
                var propertyType = Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType;
                Visit(propertyType);
                if (propertyType.IsGenericType)
                    foreach (var argument in propertyType.GetGenericArguments())
                        Visit(argument);
            }
        }
        Visit(typeof(AgentConfig));

        var covered = new SortedSet<string>(StringComparer.Ordinal)
        {
            "AgentConfig.Functions", "AgentConfig.CapabilitySources",
            "ChatClientConfig.Override", "ChatClientConfig.Middleware", "ChatClientConfig.ConfigureOptions",
            "RealtimeClientConfig.Override", "RealtimeClientConfig.Middleware",
            "ImageGenerationClientConfig.Override", "ImageGenerationClientConfig.Middleware",
            "EmbeddingsClientConfig.Override", "EmbeddingsClientConfig.Middleware",
            "TextToSpeechClientConfig.Override", "TextToSpeechClientConfig.Middleware",
            "SpeechToTextClientConfig.Override", "SpeechToTextClientConfig.Middleware",
            "HostedFilesClientConfig.Override", "HostedFilesClientConfig.Middleware",
            "ExplicitApiKeyProviderAuthentication.RuntimeRegistrationName",
            "ToolHarnessReference.Instance", "ToolHarnessReference.Context",
            "ToolHarnessReference.Dependencies", "ToolHarnessReference.MiddlewareOverrides",
            "ToolHarnessReference.SkillSources", "ToolHarnessReference.SkillStores",
            "ResilienceConfig.FunctionRetryStrategy", "ResilienceConfig.ModelRetryStrategy", "ResilienceConfig.ErrorDetector",
            "PrivacyConfig.ExternalPIIDetector", "ImageHandlingConfig.Strategy"
        };

        Assert.Equal(covered, marked);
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
        var rootClient = new FakeChatClient();
        await using var root = await new AgentRuntimeBuilder(TestChatProviderComposition.Create(rootClient))
            .WithEventComposition(TestEventApplication.Composition)
            .AddAgent("root", new AgentConfig { Name = "root", Clients = new AgentClientsConfig { Chat = TestChatProviderComposition.Chat() } })
            .BuildAsync();
        var parts = new Parts();
        var definition = parts.CreateDefinition(chatOverride: null)
            .WithChatClient(parts.Client);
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

        var error = await Assert.ThrowsAsync<AgentRunConfigurationException>(() =>
            agent.Agents.CreateAsync("worker", definition));

        Assert.Equal("RuntimeOnlyProviderConfiguration", error.Code);
        Assert.Equal("clients.Chat.middleware", error.Path);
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

        Assert.Empty(AgentConfigCopies.ProcessLocalMembers(definition.Config));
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
        config.Permissions!.Set(new PermissionOverrideSelector("Portfolio", "submit", "function/Portfolio/action/submit"), true);

        var json = HpdAgentConfigSerializer.Serialize(config);
        var restored = HpdAgentConfigSerializer.Deserialize(json)!;

        Assert.Contains("\"permissions\"", json, StringComparison.Ordinal);
        Assert.Equal(config.Permissions.Overrides, restored.Permissions!.Overrides);
        Assert.Equal(3, restored.Permissions.Overrides.Count);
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
        public Func<FunctionResultContent, bool> ErrorDetector { get; } = static _ => false;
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
                })).WithToolHarness(Harness).WithFunctionRetryStrategy(RetryStrategy).WithModelRetryStrategy(RetryStrategy).WithErrorDetector(ErrorDetector).WithExternalPIIDetector(PIIDetector).WithTavilyWebSearch(tavily => tavily.WithApiKeySecret("Tavily:TestKey")).RequirePermissionFor("Native");
            builder.ClearPermissionOverride("Native");
            builder.DisablePermissionFor("Native");
            if (chatOverride is not null)
                builder.EnsureChatClientConfig().Override = chatOverride;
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
            Assert.Same(ErrorDetector, Assert.Single(agent.Middlewares.OfType<TotalErrorThresholdMiddleware>()).CustomErrorDetector);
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
