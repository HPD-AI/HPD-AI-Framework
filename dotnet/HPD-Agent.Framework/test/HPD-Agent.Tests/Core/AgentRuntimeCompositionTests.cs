#pragma warning disable MEAI001
using System.Reflection;
using System.Runtime.CompilerServices;
using HPD.Agent.Middleware;
using HPD.Agent.Providers;
using HPD.Agent.Serialization;
using HPD.Agent.Tests.Infrastructure;
using HPD.Agent.Tests.Middleware;
using HPD.Agent.Tests.TestToolHarnesses;
using HPD.Agent.Validation;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.Core;

/// <summary>
/// <c>runtime.Composition</c> is what the runtime was built with; every definition is checked against it at
/// <c>BuildAsync</c> for a code agent and on save for a stored one; each execution lists the models it called.
/// </summary>
public sealed class AgentRuntimeCompositionTests
{
    private static string WeatherHarness => GeneratedIdentity(typeof(NamedWeatherToolHarness));

    // ── Composition ──────────────────────────────────────────────────────────

    [Fact]
    public async Task Composition_DescribesProvidersHarnessesMiddlewareEventsAndInputs()
    {
        await using var runtime = await Builder().BuildAsync();
        var composition = runtime.Composition;

        var provider = Assert.Single(composition.Providers);
        Assert.Equal("test", provider.Key);
        Assert.Equal("Test", provider.DisplayName);
        Assert.Equal([ProviderClientFamily.Chat], provider.Families);
        Assert.Empty(provider.Models);

        var weather = Assert.Single(composition.ToolHarnesses, harness => harness.Identity == WeatherHarness);
        Assert.Equal(nameof(NamedWeatherToolHarness), weather.Name);
        Assert.Equal(["get_weather", "get_forecast"], weather.Functions.Select(static function => function.Name));
        Assert.Equal("Gets weather for a city", weather.Functions[0].Description);
        Assert.All(weather.Functions, static function => Assert.False(function.RequiresApproval));

        var probe = Assert.Single(composition.ToolHarnesses, harness => harness.Identity == GeneratedIdentity(typeof(CompositionProbeHarness)));
        Assert.Equal(typeof(CompositionProbeSettings).FullName, probe.ConfigType);
        Assert.False(probe.Functions.Single(static function => function.Name == nameof(CompositionProbeHarness.Read)).RequiresApproval);
        Assert.True(probe.Functions.Single(static function => function.Name == nameof(CompositionProbeHarness.Erase)).RequiresApproval);

        var stateful = Assert.Single(composition.Middleware, middleware => middleware.Identity == CompositionProbeStatefulMiddleware.Identity);
        Assert.Equal(nameof(CompositionProbeStatefulMiddleware), stateful.Name);
        Assert.True(stateful.KeepsSessionState);
        Assert.False(stateful.KeepsThreadState);
        var configurable = Assert.Single(composition.Middleware, middleware => middleware.Identity == "TestConfigurable");
        Assert.Equal(typeof(TestConfigurableConfig).FullName, configurable.ConfigType);
        Assert.False(configurable.KeepsSessionState);

        Assert.Same(TestEventApplication.Composition.Catalog, composition.Events);
        Assert.NotEmpty(composition.Inputs.Inputs);
        Assert.Contains(composition.Inputs.Inputs, static input => input.ContractName.Contains(nameof(UserMessagesInputEvent), StringComparison.Ordinal));
    }

    [Fact]
    public async Task Composition_ListsProviderModels_WhenTheRuntimeHasAModelCatalog()
    {
        var catalog = new CountingModelCatalog(new Dictionary<string, IReadOnlyList<ProviderModelDescriptor>>
        {
            ["test"] = [new ProviderModelDescriptor("test-model") { DisplayName = "Test Model", ContextWindow = 8192 }]
        });
        await using var runtime = await Builder().WithProviderModelCatalog(catalog).BuildAsync();

        var model = Assert.Single(Assert.Single(runtime.Composition.Providers).Models);
        Assert.Equal("test-model", model.Id);
        Assert.Equal(8192, model.ContextWindow);
        _ = runtime.Composition.Providers;
        Assert.Equal(1, catalog.Reads);
    }

    [Fact]
    public async Task Composition_ListsNoModels_WhenTheModelCatalogFails()
    {
        await using var runtime = await Builder().WithProviderModelCatalog(new FailingModelCatalog()).BuildAsync();

        Assert.Empty(Assert.Single(runtime.Composition.Providers).Models);
    }

    [Fact]
    public async Task ReadingComposition_BuildsNoAgent_AndTouchesNoStore()
    {
        var sessionStore = StoreSpy<ISessionStore>.Wrap(new InMemorySessionStore(TestEventApplication.Codec));
        var agentStore = StoreSpy<IAgentStore>.Wrap(new InMemoryAgentStore());
        await using var runtime = await Builder()
            .WithSessionStore(sessionStore.Store)
            .WithAgentStore(agentStore.Store)
            .AddAgent("assistant", Definition())
            .BuildAsync();
        sessionStore.Calls.Clear();
        agentStore.Calls.Clear();

        var composition = runtime.Composition;
        _ = composition.Providers.Count + composition.ToolHarnesses.Count + composition.Middleware.Count +
            composition.Events.Events.Count + composition.Inputs.Inputs.Count;
        _ = runtime.Agents.Validate(Definition());

        Assert.Empty(runtime.Catalog.LiveAgents);
        Assert.False(runtime.Catalog.IsBuilt("assistant"));
        Assert.Empty(sessionStore.Calls);
        Assert.Empty(agentStore.Calls);
    }

    [Fact]
    public async Task Composition_IsCapturedAtBuild_AndAgentsAreBuiltFromIt()
    {
        var definition = Definition();
        definition = definition.WithToolHarness<NamedWeatherToolHarness>();
        await using var runtime = await Builder().AddAgent("assistant", definition).BuildAsync();

        var inspection = await runtime.InspectCapabilitiesAsync("assistant");

        Assert.Contains(inspection.Harnesses, static harness => harness.Id == GeneratedIdentity(typeof(NamedWeatherToolHarness)));
        Assert.Same(runtime.Composition, runtime.Composition);
    }

    // ── Section 7 checks ─────────────────────────────────────────────────────

    public static TheoryData<string, string, string> Mistakes() => new()
    {
        { nameof(UnknownProvider), AgentCompositionErrorCodes.ProviderUnknown, "'clients.Chat.provider.key' names provider 'tset'" },
        { nameof(UnsupportedFamily), AgentCompositionErrorCodes.ProviderFamilyUnsupported, "'clients.Embeddings.provider.key' names provider 'test', which does not implement the Embeddings family" },
        { nameof(ShortHarnessName), AgentCompositionErrorCodes.HarnessUnknown, "'toolHarnesses[0].name' names harness 'NamedWeatherToolHarness'" },
        { nameof(UnknownFunction), AgentCompositionErrorCodes.HarnessFunctionUnknown, "'toolHarnesses[0].functions[1]' names 'get_wether'" },
        { nameof(UnknownMiddleware), AgentCompositionErrorCodes.MiddlewareUnknown, "'middlewares[0].name' names middleware 'TestConfiguredFrist'" },
    };

    private static readonly Dictionary<string, (Func<AgentConfig, AgentConfig> Apply, string? Suggestion)> MistakeDefinitions = new()
    {
        [nameof(UnknownProvider)] = (UnknownProvider, "test"),
        [nameof(UnsupportedFamily)] = (UnsupportedFamily, null),
        [nameof(ShortHarnessName)] = (ShortHarnessName, WeatherHarness),
        [nameof(UnknownFunction)] = (UnknownFunction, "get_weather"),
        [nameof(UnknownMiddleware)] = (UnknownMiddleware, "TestConfiguredFirst"),
    };

    private static AgentConfig UnknownProvider(AgentConfig config) => config.WithChatClientConfig(c => c with { Provider = new ProviderReference { Key = "tset" } });

    private static AgentConfig UnsupportedFamily(AgentConfig config) =>
        config with { Clients = config.Clients with { Embeddings = new EmbeddingsClientConfig { Provider = new ProviderReference { Key = "test" } } } };

    private static AgentConfig ShortHarnessName(AgentConfig config) =>
        config with { ToolHarnesses = config.ToolHarnesses.Add(new ToolHarnessReference { Name = nameof(NamedWeatherToolHarness) }) };

    private static AgentConfig UnknownFunction(AgentConfig config)
    {
        config = config.WithToolHarness<NamedWeatherToolHarness>();
        return config with { ToolHarnesses = [config.ToolHarnesses[0] with { Functions = ["get_weather", "get_wether"] }] };
    }

    private static AgentConfig UnknownMiddleware(AgentConfig config) =>
        config with { Middlewares = config.Middlewares.Add(new MiddlewareReference { Name = "TestConfiguredFrist" }) };

    [Theory]
    [MemberData(nameof(Mistakes))]
    public async Task CodeAgent_WithTheMistake_FailsAtBuildAsync(string mistake, string code, string message)
    {
        var definition = Definition();
        definition = MistakeDefinitions[mistake].Apply(definition);

        var refused = await Assert.ThrowsAsync<ValidationException>(() =>
            Builder().AddAgent("assistant", definition).BuildAsync());

        AssertError(refused.Errors, code, message, MistakeDefinitions[mistake].Suggestion);
    }

    [Theory]
    [MemberData(nameof(Mistakes))]
    public async Task StoredAgent_WithTheMistake_IsRefusedOnCreateAndUpdate_AndValidateReportsIt(
        string mistake, string code, string message)
    {
        var store = new InMemoryAgentStore();
        await using var runtime = await Builder().WithAgentStore(store).BuildAsync();
        var definition = Definition();
        definition = MistakeDefinitions[mistake].Apply(definition);
        var suggestion = MistakeDefinitions[mistake].Suggestion;

        AssertError(runtime.Agents.Validate(definition), code, message, suggestion);
        var created = await Assert.ThrowsAsync<ValidationException>(() => runtime.Agents.CreateAsync("stored", definition));
        AssertError(created.Errors, code, message, suggestion);
        Assert.Empty(await store.ListIdsAsync());

        await runtime.Agents.CreateAsync("stored", Definition());
        var updated = await Assert.ThrowsAsync<ValidationException>(() => runtime.Agents.UpdateAsync("stored", definition));
        AssertError(updated.Errors, code, message, suggestion);
        Assert.Empty((await runtime.Agents.GetAsync("stored"))!.Config.ToolHarnesses);
    }

    [Fact]
    public async Task ProviderKey_MatchesAnAliasIgnoringCase()
    {
        await using var runtime = await new AgentRuntimeBuilder(AliasedComposition())
            .WithEventComposition(TestEventApplication.Composition)
            .BuildAsync();
        var definition = Definition();
        definition = definition.WithChatClientConfig(c => c with { Provider = new ProviderReference { Key = "Tester" } });

        Assert.Empty(runtime.Agents.Validate(definition));
        Assert.Equal(["tester"], Assert.Single(runtime.Composition.Providers).Aliases);
    }

    [Fact]
    public async Task ProviderRule_IsSkipped_ForAFamilyWithAProcessLocalClient()
    {
        var definition = Definition();
        definition = definition with { Clients = definition.Clients with { Embeddings = new EmbeddingsClientConfig
        {
            Provider = new ProviderReference { Key = "test" },
            Override = ClientOverride<IEmbeddingGenerator>.Borrow(new NullEmbeddingGenerator())
        } } };
        definition = definition.WithChatClientConfig(c => c with { Override = ClientOverride<IChatClient>.Borrow(new ScriptedModelsChatClient()) });
        definition = definition.WithChatClientConfig(c => c with { Provider = new ProviderReference { Key = "absent" } });

        await using var runtime = await Builder().AddAgent("assistant", definition).BuildAsync();

        Assert.Single(await runtime.Agents.ListAsync());
    }

    [Fact]
    public async Task Errors_ReportEveryMistakeOfTheDefinition()
    {
        await using var runtime = await Builder().BuildAsync();
        var definition = Definition();
        definition = UnknownProvider(definition);
        definition = ShortHarnessName(definition);
        definition = UnknownMiddleware(definition);

        var errors = runtime.Agents.Validate(definition);

        Assert.Equal(
            [AgentCompositionErrorCodes.ProviderUnknown, AgentCompositionErrorCodes.HarnessUnknown, AgentCompositionErrorCodes.MiddlewareUnknown],
            errors.Select(static error => error[..error.IndexOf(':')]));
    }

    [Fact]
    public async Task HarnessFunctions_AcceptDeclaredMembersAndQualifiedNames()
    {
        await using var runtime = await Builder().BuildAsync();
        var definition = Definition();
        definition = definition.WithToolHarness<NamedWeatherToolHarness>();
        definition = definition with { ToolHarnesses = [definition.ToolHarnesses[0] with { Functions = ["get_weather", "NamedWeatherToolHarness.get_forecast", "GetWeather"] }] };

        Assert.Empty(runtime.Agents.Validate(definition));
    }

    // ── Models of an execution ───────────────────────────────────────────────

    [Fact]
    public async Task Run_ThatCallsTwoModels_ListsBothInFirstUseOrder()
    {
        var client = new ScriptedModelsChatClient();
        var definition = Definition();
        definition = definition.WithToolHarness<NamedWeatherToolHarness>();
        await using var runtime = await Builder(client).AddAgent("assistant", definition).BuildAsync();
        var first = (await runtime.CreateSessionAsync()).Key;
        var sessionId = first.SessionId;

        await runtime.RunAsync("weather?", sessionId, first.ThreadId);

        var execution = Assert.Single((await runtime.Executions.ListAsync(first))!);
        Assert.Equal(
            [new ThreadExecutionModel("test", "model-a"), new ThreadExecutionModel("test", "model-b")],
            execution.Models);
        Assert.Equal(2, client.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecutionModels_SurviveAStoreRoundTrip(bool fileStore)
    {
        var directory = Path.Combine(Path.GetTempPath(), $"hpd-models-{Guid.NewGuid():N}");
        try
        {
            ISessionStore Open() => fileStore
                ? new FileSessionStore(directory, TestEventApplication.Codec)
                : _memory ??= new InMemorySessionStore(TestEventApplication.Codec);

            ThreadKey first;
            await using (var runtime = await Builder(new ScriptedModelsChatClient())
                             .WithSessionStore(Open())
                             .AddAgent("assistant", WeatherDefinition())
                             .BuildAsync())
            {
                first = (await runtime.CreateSessionAsync()).Key;
                await runtime.RunAsync("weather?", first.SessionId, first.ThreadId);
            }

            await using var reopened = await Builder(new ScriptedModelsChatClient())
                .WithSessionStore(Open())
                .AddAgent("assistant", WeatherDefinition())
                .BuildAsync();
            var execution = Assert.Single((await reopened.Executions.ListAsync(first))!);
            Assert.Equal(
                [new ThreadExecutionModel("test", "model-a"), new ThreadExecutionModel("test", "model-b")],
                execution.Models);
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    private InMemorySessionStore? _memory;

    private static AgentConfig WeatherDefinition()
    {
        var definition = Definition();
        definition = definition.WithToolHarness<NamedWeatherToolHarness>();
        return definition;
    }

    [Fact]
    public void Projector_FoldsModelCallsAndProviderOperations_InFirstUseOrder_SkippingRepeats()
    {
        AgentEvent[] events =
        [
            Sequenced(1, new ThreadExecutionStartedEvent("run-1", "assistant", DateTimeOffset.UnixEpoch)),
            Sequenced(2, Turn("openai", "gpt-a")),
            Sequenced(3, Usage("openai", "embed-1")),
            Sequenced(4, Turn("openai", "gpt-a")),
            Sequenced(5, Turn("anthropic", "claude")),
            Sequenced(6, Turn(null, null)),
            Sequenced(7, new ThreadExecutionFinishedEvent("run-1", "assistant", ThreadExecutionOutcome.Succeeded, DateTimeOffset.UnixEpoch, null)),
        ];

        Assert.All(events, static evt => Assert.True(ThreadExecutionProjector.IsProjectionEvent(evt)));
        var execution = Assert.Single(ThreadExecutionProjector.Project("assistant", "s", "main", events));

        Assert.Equal(
            [new ThreadExecutionModel("openai", "gpt-a"), new ThreadExecutionModel("openai", "embed-1"), new ThreadExecutionModel("anthropic", "claude")],
            execution.Models);

        static AgentEvent Turn(string? provider, string? model) => new AgentTurnFinishedEvent(
            "turn-1", 0, Guid.NewGuid().ToString("N"), null, 1, ProviderClientFamily.Chat,
            ProviderOperationOutcome.Succeeded, null, provider, model, null, ProviderAttemptKind.Initial, null) { ThreadExecutionId = "run-1" };

        static AgentEvent Usage(string provider, string model) => new ProviderOperationUsageEvent(
            "turn-1", Guid.NewGuid().ToString("N"), null, 1, ProviderOperationKind.Embeddings,
            ProviderClientFamily.Embeddings, ProviderOperationOutcome.Succeeded, null, provider, model, null)
        { ThreadExecutionId = "run-1" };

        static AgentEvent Sequenced(long sequence, AgentEvent evt) => evt with { ThreadSequenceNumber = sequence };
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private static void AssertError(IReadOnlyList<string> errors, string code, string message, string? suggestion)
    {
        var error = Assert.Single(errors, error => error.StartsWith(code + ": ", StringComparison.Ordinal));
        Assert.Contains(message, error, StringComparison.Ordinal);
        if (suggestion is not null)
            Assert.EndsWith($"Did you mean '{suggestion}'?", error, StringComparison.Ordinal);
    }

    private static string GeneratedIdentity(Type harness) =>
        $"{harness.Assembly.GetName().Name}:{harness.Namespace}:{harness.Name}";

    private static AgentRuntimeBuilder Builder(IChatClient? client = null) =>
        new AgentRuntimeBuilder(TestChatProviderComposition.Create(client ?? new ScriptedModelsChatClient()))
            .WithEventComposition(TestEventApplication.Composition);

    private static AgentConfig Definition() => new()
    {
        Name = "assistant",
        MaxAgenticIterations = 5,
        Clients = new AgentClientsConfig { Chat = TestChatProviderComposition.Chat() }
    };

    private static ProviderComposition AliasedComposition()
    {
        var inner = TestChatProviderComposition.Create(new ScriptedModelsChatClient());
        var fragment = inner.Fragments.Single();
        return ProviderComposition.Create([
            new ProviderManifestFragment(
                [new AliasedDescriptor(fragment.Descriptors.Single())],
                fragment.RuntimeFactories,
                fragment.SerializationContracts,
                fragment.SecretAliases)
        ]);
    }

    private sealed class AliasedDescriptor(IProviderDescriptor inner) : IProviderDescriptor
    {
        public string ProviderKey => inner.ProviderKey;
        public string DisplayName => inner.DisplayName;
        public Uri? DocumentationUri => inner.DocumentationUri;
        public IReadOnlyDictionary<ProviderClientFamily, ProviderFamilyDescriptor> Families => inner.Families;
        public IReadOnlyDictionary<string, ProviderBackendDescriptor> Backends => inner.Backends;
        public IReadOnlyList<string> Aliases => ["tester"];
    }

    /// <summary>Answers the first call with a weather tool call from model-a and the second with text from model-b.</summary>
    private sealed class ScriptedModelsChatClient : IChatClient
    {
        private int _calls;

        public int Calls => Volatile.Read(ref _calls);

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            GetStreamingResponseAsync(messages, options, cancellationToken).ToChatResponseAsync(cancellationToken);

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            await Task.Yield();
            if (Interlocked.Increment(ref _calls) == 1)
            {
                yield return new ChatResponseUpdate(ChatRole.Assistant,
                    [new FunctionCallContent("call-1", "get_weather", new Dictionary<string, object?> { ["city"] = "Paris" })])
                {
                    ModelId = "model-a",
                    FinishReason = ChatFinishReason.ToolCalls
                };
                yield break;
            }
            yield return new ChatResponseUpdate(ChatRole.Assistant, "Sunny.")
            {
                ModelId = "model-b",
                FinishReason = ChatFinishReason.Stop
            };
        }

        public object? GetService(Type serviceType, object? serviceKey = null) =>
            serviceType == typeof(ChatClientMetadata) ? new ChatClientMetadata("scripted", null, "model-a") : null;

        public void Dispose() { }
    }

    private sealed class NullEmbeddingGenerator : IEmbeddingGenerator<string, Embedding<float>>
    {
        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new GeneratedEmbeddings<Embedding<float>>());

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose() { }
    }

    private sealed class CountingModelCatalog(IReadOnlyDictionary<string, IReadOnlyList<ProviderModelDescriptor>> models)
        : IProviderModelCatalog
    {
        public int Reads { get; private set; }

        public ValueTask<IReadOnlyDictionary<string, IReadOnlyList<ProviderModelDescriptor>>> GetModelsAsync(
            IReadOnlyList<string> providerKeys, CancellationToken cancellationToken = default)
        {
            Reads++;
            return ValueTask.FromResult(models);
        }
    }

    private sealed class FailingModelCatalog : IProviderModelCatalog
    {
        public ValueTask<IReadOnlyDictionary<string, IReadOnlyList<ProviderModelDescriptor>>> GetModelsAsync(
            IReadOnlyList<string> providerKeys, CancellationToken cancellationToken = default) =>
            throw new HttpRequestException("catalog unavailable");
    }

    /// <summary>Forwards every call of a store interface to the store it wraps and records the member called.</summary>
    public class StoreSpy<T> : DispatchProxy where T : class
    {
        private T _inner = null!;

        public List<string> Calls { get; } = [];

        public T Store => (T)(object)this;

        public static StoreSpy<T> Wrap(T inner)
        {
            var proxy = DispatchProxy.Create<T, StoreSpy<T>>();
            var spy = (StoreSpy<T>)(object)proxy;
            spy._inner = inner;
            return spy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            ArgumentNullException.ThrowIfNull(targetMethod);
            lock (Calls)
                Calls.Add(targetMethod.Name);
            try
            {
                return targetMethod.Invoke(_inner, args);
            }
            catch (TargetInvocationException exception) when (exception.InnerException is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(exception.InnerException).Throw();
                throw;
            }
        }
    }
}

/// <summary>A harness with settings and a function that requires permission, described by the composition.</summary>
public sealed class CompositionProbeHarness(IConfig<CompositionProbeSettings> settings)
{
    /// <summary>The harness settings.</summary>
    public IConfig<CompositionProbeSettings> Settings { get; } = settings;

    /// <summary>Reads a value.</summary>
    [AIFunction, AIDescription("Reads a value")]
    public string Read(string key) => key;

    /// <summary>Erases a value.</summary>
    [AIFunction, AIDescription("Erases a value"), RequiresPermission]
    public string Erase(string key) => key;
}

/// <summary>Settings of <see cref="CompositionProbeHarness"/>.</summary>
public sealed record CompositionProbeSettings
{
    /// <summary>The most values read at once.</summary>
    public int Limit { get; init; } = 3;
}

/// <summary>Session state kept by <see cref="CompositionProbeStatefulMiddleware"/>.</summary>
[MiddlewareState(Persistent = true, Scope = StateScope.Session)]
public sealed record CompositionProbeSessionState
{
    /// <summary>Turns seen in the session.</summary>
    public int Turns { get; init; }
}

/// <summary>A middleware that keeps session state, described by the composition.</summary>
[Middleware(Identity)]
public sealed class CompositionProbeStatefulMiddleware : IAgentMiddleware
{
    /// <summary>The middleware identity.</summary>
    public const string Identity = "composition-probe-stateful";

    /// <inheritdoc />
    public Task BeforeMessageTurnAsync(BeforeMessageTurnContext context, CancellationToken cancellationToken)
    {
        context.UpdateMiddlewareState<CompositionProbeSessionState>(static state => state with { Turns = state.Turns + 1 });
        return Task.CompletedTask;
    }
}
