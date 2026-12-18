#pragma warning disable MEAI001
using System.Reflection;
using HPD.Agent.MCP;
using HPD.Agent.Middleware.Image;
using HPD.Agent.Providers;
using HPD.Agent.Serialization;
using HPD.Agent.Tests.Infrastructure;
using HPD.Agent.Validation;
using Microsoft.Extensions.AI;

namespace HPD.Agent.Tests.Core;

/// <summary>
/// <c>runtime.Agents</c> reads every definition with its portable part and a description of its process-local parts,
/// and stores only definitions without process-local parts.
/// </summary>
public sealed class AgentDefinitionReadTests
{
    private const string LiteralKey = "sk-literal-never-shown-4711";

    /// <summary>
    /// Every <see cref="ProcessLocalAttribute"/> member reachable from <see cref="AgentConfig"/>, with how to set it, the
    /// path it is described at, and its kind. A member marked process-local that is missing here fails
    /// <see cref="EveryProcessLocalMember_IsDescribed_Refused_AndLeftOutOfThePortablePart"/>.
    /// </summary>
    private static readonly Dictionary<string, (string Path, string Kind, Action<AgentConfig> Set)> Members = new()
    {
        ["AgentConfig.Functions"] = ("functions[0]", ProcessLocalPartKinds.Function,
            config => config.Functions.Add(AIFunctionFactory.Create(() => "native", "Native"))),
        ["AgentConfig.CapabilitySources"] = ("capabilitySources[0]", ProcessLocalPartKinds.CapabilitySource,
            config => config.CapabilitySources.Add(new AgentCapabilitySourceRegistration(
                new ProbeSourceFactory(), CapabilitySourceInitialLoadPolicy.Required,
                CapabilitySourceRefreshFailurePolicy.RetainLastKnownGood))),
        ["AgentConfig.McpOptions"] = ("mcpOptions", ProcessLocalPartKinds.McpOptions,
            config => config.WithMcpOptions(static options => options.FailOnServerError = false)),
        ["ChatClientSettings.Override"] = ("clients.Chat.override", ProcessLocalPartKinds.Client,
            config => config.UpdateChatClientConfig(c => c with { Override = ClientOverride<IChatClient>.Borrow(new FakeChatClient()) })),
        ["ChatClientSettings.Middleware"] = ("clients.Chat.middleware[0]", ProcessLocalPartKinds.ClientMiddleware,
            config => config.UpdateChatClientConfig(c => c with { Middleware = c.Middleware.Add(static (client, _) => client) })),
        ["ChatClientSettings.ConfigureOptions"] = ("clients.Chat.configureOptions", ProcessLocalPartKinds.ChatOptions,
            config => config.UpdateChatClientConfig(c => c with { ConfigureOptions = static _ => { } })),
        ["RealtimeClientSettings.Override"] = ("clients.Realtime.override", ProcessLocalPartKinds.Client,
            config => Update<RealtimeClientSettings>(config, ProviderClientFamily.Realtime, c => c with { Override = ClientOverride<IRealtimeClient>.Borrow(Probe.Create<IRealtimeClient>().Client) })),
        ["RealtimeClientSettings.Middleware"] = ("clients.Realtime.middleware[0]", ProcessLocalPartKinds.ClientMiddleware,
            config => Update<RealtimeClientSettings>(config, ProviderClientFamily.Realtime, c => c with { Middleware = c.Middleware.Add(static (client, _) => client) })),
        ["ImageGenerationClientSettings.Override"] = ("clients.ImageGeneration.override", ProcessLocalPartKinds.Client,
            config => Update<ImageGenerationClientSettings>(config, ProviderClientFamily.ImageGeneration, c => c with { Override = ClientOverride<IImageGenerator>.Borrow(Probe.Create<IImageGenerator>().Client) })),
        ["ImageGenerationClientSettings.Middleware"] = ("clients.ImageGeneration.middleware[0]", ProcessLocalPartKinds.ClientMiddleware,
            config => Update<ImageGenerationClientSettings>(config, ProviderClientFamily.ImageGeneration, c => c with { Middleware = c.Middleware.Add(static (client, _) => client) })),
        ["EmbeddingsClientSettings.Override"] = ("clients.Embeddings.override", ProcessLocalPartKinds.Client,
            config => Update<EmbeddingsClientSettings>(config, ProviderClientFamily.Embeddings, c => c with { Override = ClientOverride<IEmbeddingGenerator>.Borrow(Probe.Create<IEmbeddingGenerator<string, Embedding<float>>>().Client) })),
        ["EmbeddingsClientSettings.Middleware"] = ("clients.Embeddings.middleware[0]", ProcessLocalPartKinds.ClientMiddleware,
            config => Update<EmbeddingsClientSettings>(config, ProviderClientFamily.Embeddings, c => c with { Middleware = c.Middleware.Add(static (client, _) => client) })),
        ["TextToSpeechClientSettings.Override"] = ("clients.TextToSpeech.override", ProcessLocalPartKinds.Client,
            config => Update<TextToSpeechClientSettings>(config, ProviderClientFamily.TextToSpeech, c => c with { Override = ClientOverride<ITextToSpeechClient>.Borrow(Probe.Create<ITextToSpeechClient>().Client) })),
        ["TextToSpeechClientSettings.Middleware"] = ("clients.TextToSpeech.middleware[0]", ProcessLocalPartKinds.ClientMiddleware,
            config => Update<TextToSpeechClientSettings>(config, ProviderClientFamily.TextToSpeech, c => c with { Middleware = c.Middleware.Add(static (client, _) => client) })),
        ["SpeechToTextClientSettings.Override"] = ("clients.SpeechToText.override", ProcessLocalPartKinds.Client,
            config => Update<SpeechToTextClientSettings>(config, ProviderClientFamily.SpeechToText, c => c with { Override = ClientOverride<ISpeechToTextClient>.Borrow(Probe.Create<ISpeechToTextClient>().Client) })),
        ["SpeechToTextClientSettings.Middleware"] = ("clients.SpeechToText.middleware[0]", ProcessLocalPartKinds.ClientMiddleware,
            config => Update<SpeechToTextClientSettings>(config, ProviderClientFamily.SpeechToText, c => c with { Middleware = c.Middleware.Add(static (client, _) => client) })),
        ["HostedFilesClientSettings.Override"] = ("clients.HostedFiles.override", ProcessLocalPartKinds.Client,
            config => Update<HostedFilesClientSettings>(config, ProviderClientFamily.HostedFiles, c => c with { Override = ClientOverride<IHostedFileClient>.Borrow(Probe.Create<IHostedFileClient>().Client) })),
        ["HostedFilesClientSettings.Middleware"] = ("clients.HostedFiles.middleware[0]", ProcessLocalPartKinds.ClientMiddleware,
            config => Update<HostedFilesClientSettings>(config, ProviderClientFamily.HostedFiles, c => c with { Middleware = c.Middleware.Add(static (client, _) => client) })),
        ["DecisionClientSettings.Override"] = ("clients.Decision.override", ProcessLocalPartKinds.Client,
            config => Update<DecisionClientSettings>(config, ProviderClientFamily.Decision, c => c with { Override = ClientOverride<IDecisionClient>.Borrow(Probe.Create<IDecisionClient>().Client) })),
        ["DecisionClientSettings.Middleware"] = ("clients.Decision.middleware[0]", ProcessLocalPartKinds.ClientMiddleware,
            config => Update<DecisionClientSettings>(config, ProviderClientFamily.Decision, c => c with { Middleware = c.Middleware.Add(static (client, _) => client) })),
        ["ModelCatalogClientSettings.Override"] = ("clients.ModelCatalog.override", ProcessLocalPartKinds.Client,
            config => Update<ModelCatalogClientSettings>(config, ProviderClientFamily.ModelCatalog, c => c with { Override = ClientOverride<IModelCatalogClient>.Borrow(Probe.Create<IModelCatalogClient>().Client) })),
        ["ModelCatalogClientSettings.Middleware"] = ("clients.ModelCatalog.middleware[0]", ProcessLocalPartKinds.ClientMiddleware,
            config => Update<ModelCatalogClientSettings>(config, ProviderClientFamily.ModelCatalog, c => c with { Middleware = c.Middleware.Add(static (client, _) => client) })),
        ["ExplicitApiKeyProviderAuthentication.RuntimeRegistrationName"] = ("clients.Chat.provider.authentication", ProcessLocalPartKinds.Credential,
            config => config.UpdateChatClientConfig(c => c with { Provider = new ProviderReference
            {
                Key = "test",
                Authentication = ExplicitApiKeyProviderAuthentication.FromLiteral(LiteralKey)
            } })),
        ["ToolHarnessReference.Instance"] = ("toolHarnesses[0].instance", ProcessLocalPartKinds.HarnessInstance,
            config => config.ToolHarnesses.Add(new ToolHarnessReference { Name = nameof(CounterHarness), Instance = new CounterHarness() })),
        ["ToolHarnessReference.Context"] = ("toolHarnesses[0].context", ProcessLocalPartKinds.HarnessContext,
            config => config.ToolHarnesses.Add(new ToolHarnessReference { Name = nameof(CounterHarness), Context = Probe.Create<IToolMetadata>().Client })),
        ["ToolHarnessReference.Dependencies"] = ("toolHarnesses[0].dependencies[0]", ProcessLocalPartKinds.HarnessDependency,
            config => config.ToolHarnesses.Add(new ToolHarnessReference
            {
                Name = nameof(CounterHarness),
                Dependencies = new Dictionary<Type, object> { [typeof(TimeProvider)] = TimeProvider.System }
            })),
        ["ToolHarnessReference.MiddlewareOverrides"] = ("toolHarnesses[0].middlewareOverrides[0]", ProcessLocalPartKinds.HarnessMiddlewareOverride,
            config => config.ToolHarnesses.Add(new ToolHarnessReference
            {
                Name = nameof(CounterHarness),
                MiddlewareOverrides = new Dictionary<Type, ToolHarnessMiddlewareFactory>
                {
                    [typeof(object)] = static _ => throw new InvalidOperationException("invoked")
                }
            })),
        ["ToolHarnessReference.SkillSources"] = ("toolHarnesses[0].skillSources[0]", ProcessLocalPartKinds.SkillSource,
            config => config.ToolHarnesses.Add(new ToolHarnessReference
            {
                Name = nameof(CounterHarness),
                SkillSources = [Probe.Create<ISkillSource>().Client]
            })),
        ["ToolHarnessReference.SkillStores"] = ("toolHarnesses[0].skillStores[0]", ProcessLocalPartKinds.SkillStore,
            config => config.ToolHarnesses.Add(new ToolHarnessReference
            {
                Name = nameof(CounterHarness),
                SkillStores = [new ToolHarnessSkillStoreSource(
                    new ContentStoreSkillStore(new InMemoryContentStore(), ContentStoreScopes.Skills),
                    new SkillQuery(IdPrefix: "support."))]
            })),
        ["ResilienceConfig.FunctionRetryStrategy"] = ("resilience.functionRetryStrategy", ProcessLocalPartKinds.RetryStrategy,
            config => config.WithFunctionRetryStrategy(static (_, _, _) => Task.FromResult<TimeSpan?>(null))),
        ["ResilienceConfig.ModelRetryStrategy"] = ("resilience.modelRetryStrategy", ProcessLocalPartKinds.RetryStrategy,
            config => config.WithModelRetryStrategy(static (_, _, _) => Task.FromResult<TimeSpan?>(null))),
        ["PrivacyConfig.ExternalPIIDetector"] = ("privacy.externalPIIDetector", ProcessLocalPartKinds.PiiDetector,
            config => config.WithExternalPIIDetector(static (_, _) => Task.FromResult<IEnumerable<PIIMatch>>([]))),
        ["ImageHandlingConfig.Strategy"] = ("imageHandling.strategy", ProcessLocalPartKinds.ImageStrategy,
            config => config.ImageHandling = new ImageHandlingConfig { Strategy = Probe.Create<IImageStrategy>().Client }),
        ["ChatClientSettings.RuntimeResponseFormat"] = ("clients.Chat.runtimeResponseFormat", ProcessLocalPartKinds.SettingsMember,
            config => config.UpdateChatClientConfig(c => c with { RuntimeResponseFormat = ChatResponseFormat.Json })),
        ["AgentToolsSettings.Mode"] = ("tools.mode", ProcessLocalPartKinds.SettingsMember,
            config => config.Tools = config.Tools with { Mode = ChatToolMode.RequireAny }),
        ["AgentToolsSettings.Additional"] = ("tools.additional[0]", ProcessLocalPartKinds.Function,
            config => config.Tools = config.Tools with { Additional = [AIFunctionFactory.Create(() => "native", "Extra")] }),
        ["AgentToolsSettings.ClientAppProviders"] = ("tools.clientAppProviders[0]", ProcessLocalPartKinds.SettingsMember,
            config => config.Tools = config.Tools with { ClientAppProviders = [new HPD.Agent.ClientTools.ClientAppProviderReference { Name = "app" }] }),
        ["StreamingSettings.Callback"] = ("streaming.callback", ProcessLocalPartKinds.SettingsMember,
            config => config.Streaming = config.Streaming with { Callback = static _ => Task.CompletedTask })
    };

    /// <summary>
    /// The process-local walk describes every member marked <see cref="ProcessLocalAttribute"/>: setting the member
    /// produces exactly one part with a kind, a description, and details, at the path the serializer refuses, and the
    /// portable part leaves it out.
    /// </summary>
    [Fact]
    public void EveryProcessLocalMember_IsDescribed_Refused_AndLeftOutOfThePortablePart()
    {
        Assert.Equal(MarkedMembers(), new SortedSet<string>(Members.Keys, StringComparer.Ordinal));
        var kinds = AllKinds();

        foreach (var (member, (path, kind, set)) in Members)
        {
            var config = new AgentConfig { Name = "local" };
            set(config);

            var part = Assert.Single(AgentConfigCopies.ProcessLocalParts(config));
            Assert.True(path == part.Path, $"{member}: described at '{part.Path}', expected '{path}'.");
            Assert.True(kind == part.Kind, $"{member}: described as '{part.Kind}', expected '{kind}'.");
            Assert.Contains(part.Kind, kinds);
            Assert.False(string.IsNullOrWhiteSpace(part.Description), $"{member} has no description.");
            Assert.NotEmpty(part.Details);
            Assert.All(part.Details, detail => Assert.False(string.IsNullOrWhiteSpace(detail.Value)));

            var refused = Assert.Throws<AgentRunConfigurationException>(() => config.ToPortable());
            Assert.Equal(path, refused.Path);
            Assert.Empty(AgentConfigCopies.ProcessLocalParts(AgentConfigCopies.PortablePart(config)));
        }
    }

    [Fact]
    public async Task ReadingACodeAgent_DescribesEveryKind_WithoutInvokingItsPartsOrClients()
    {
        var parts = new EveryKind();
        await using var runtime = await Runtime()
            .AddAgent("coded", parts.Definition, isDefault: true)
            .BuildAsync();

        var definition = (await runtime.Agents.GetAsync("coded"))!;
        var listed = Assert.Single(await runtime.Agents.ListAsync(), entry => entry.Id == "coded");

        Assert.Equal(AgentDefinitionSource.Code, definition.Source);
        Assert.Equal(AllKinds(), definition.ProcessLocal.Select(static part => part.Kind).ToHashSet());
        Assert.Equal(
            definition.ProcessLocal.Select(static part => part.Path),
            listed.ProcessLocal.Select(static part => part.Path));
        Assert.Empty(AgentConfigCopies.ProcessLocalParts(definition.Config));
        Assert.NotNull(HpdAgentConfigSerializer.Serialize(definition.Config));
        parts.AssertNothingInvoked();

        var chat = Part(definition, "clients.Chat.override");
        Assert.Equal(ProcessLocalPartKinds.Client, chat.Kind);
        Assert.Equal("probe-provider", chat.Details["provider"]);
        Assert.Equal("probe-model", chat.Details["model"]);
        Assert.Equal("https://api.example.com:8443/v1/chat", chat.Details["endpoint"]);
        Assert.Equal("borrowed", chat.Details["ownership"]);
        Assert.Equal("probe-embeddings", Part(definition, "clients.Embeddings.override").Details["provider"]);
        Assert.Equal("embedding-model", Part(definition, "clients.Embeddings.override").Details["model"]);

        var middleware = Part(definition, "clients.Chat.middleware[0]");
        Assert.Equal(typeof(EveryKind).FullName!.Replace('+', '.'), middleware.Details["declaringType"]);
        Assert.Equal("WrapChat", middleware.Details["method"]);
        Assert.Equal("constructor (lambda)", Part(definition, "clients.Chat.configureOptions").Details["method"]);

        var function = Part(definition, "functions[0]");
        Assert.Equal("Lookup", function.Details["name"]);
        Assert.Equal("Looks a value up.", function.Details["description"]);

        var credential = Part(definition, "clients.Chat.provider.authentication");
        Assert.Equal("test", credential.Details["provider"]);
        Assert.Equal("set", credential.Details["literalKey"]);

        var harness = Part(definition, "toolHarnesses[0].instance");
        Assert.EndsWith($":{nameof(CounterHarness)}", harness.Details["harness"]);
        Assert.Equal(typeof(CounterHarness).FullName, harness.Details["type"]);
        Assert.Equal("System.TimeProvider", Part(definition, "toolHarnesses[1].dependencies[0]").Details["serviceType"]);
        Assert.Equal("support.", Part(definition, "toolHarnesses[1].skillStores[0]").Details["idPrefix"]);
        Assert.Equal("false", Part(definition, "mcpOptions").Details["failOnServerError"]);
        Assert.Contains("httpClientFactory", Part(definition, "mcpOptions").Details.Keys);
        Assert.Equal("function", Part(definition, "resilience.functionRetryStrategy").Details["appliesTo"]);
        Assert.Equal("model", Part(definition, "resilience.modelRetryStrategy").Details["appliesTo"]);
        Assert.Equal(ProcessLocalPartKinds.SettingsMember, Part(definition, "streaming.callback").Kind);
    }

    /// <summary>
    /// A portable copy of a definition refuses, rather than silently drops, a process-local member of a settings section, and the copy a
    /// code definition makes of itself keeps it.
    /// </summary>
    [Fact]
    public void ProcessLocalMembersOfSettingsSections_AreRefusedByAPortableCopy_AndKeptByAClone()
    {
        var config = new AgentConfig { Name = "local" };
        config.Tools = config.Tools with { Additional = [AIFunctionFactory.Create(() => "x", "Extra")], Mode = ChatToolMode.RequireAny };
        config.Streaming = config.Streaming with { CoalesceDeltas = true, Callback = static _ => Task.CompletedTask };

        var refused = Assert.Throws<AgentRunConfigurationException>(() => config.ToPortable());
        Assert.Equal("tools.mode", refused.Path);
        Assert.Throws<AgentRunConfigurationException>(() => HpdAgentConfigSerializer.Serialize(config));
        Assert.Equal(["tools.mode", "tools.additional[0]", "streaming.callback"],
            AgentConfigCopies.ProcessLocalParts(config).Select(static part => part.Path));

        var clone = AgentConfigCopies.Clone(config);
        Assert.Equal(1, clone.Tools.Additional.Length);
        Assert.NotNull(clone.Streaming.Callback);
        Assert.True(clone.Streaming.CoalesceDeltas);

        var portable = AgentConfigCopies.PortablePart(config);
        Assert.Empty(AgentConfigCopies.ProcessLocalParts(portable));
        Assert.True(portable.Streaming.CoalesceDeltas);
        Assert.NotNull(HpdAgentConfigSerializer.Serialize(portable));
    }

    [Fact]
    public async Task ReadingACodeAgentWithALiteralKey_NeverContainsTheKey()
    {
        var definition = new AgentConfig { Name = "keyed", Clients = new ClientsSettings { Chat = TestChatProviderComposition.Chat() } }
            .WithProvider("test", "test-model", LiteralKey.AsSpan());
        await using var runtime = await Runtime().AddAgent("keyed", definition).BuildAsync();

        var read = (await runtime.Agents.GetAsync("keyed"))!;
        var listed = await runtime.Agents.ListAsync();

        var credential = Assert.Single(read.ProcessLocal);
        Assert.Equal(ProcessLocalPartKinds.Credential, credential.Kind);
        Assert.Equal("set", credential.Details["literalKey"]);
        var registration = ((ExplicitApiKeyProviderAuthentication)definition.Clients.Chat!.Provider!.Authentication!).RuntimeRegistrationName;
        var everything = string.Join("\n",
            Text(read.ProcessLocal),
            Text(listed.SelectMany(static entry => entry.ProcessLocal)),
            HpdAgentConfigSerializer.Serialize(read.Config),
            string.Join("\n", listed.Select(static entry => HpdAgentConfigSerializer.Serialize(entry.Config))),
            read.ToString());
        Assert.DoesNotContain(LiteralKey, everything, StringComparison.Ordinal);
        Assert.DoesNotContain(registration, everything, StringComparison.Ordinal);

        var refused = await Assert.ThrowsAsync<AgentDefinitionProcessLocalException>(
            () => runtime.Agents.CreateAsync("stored-keyed", definition));
        Assert.DoesNotContain(LiteralKey, refused.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(LiteralKey, string.Join("\n", runtime.Agents.Validate(definition)), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AStoredAgent_HasNoProcessLocalParts()
    {
        await using var runtime = await Runtime(new InMemoryAgentStore())
            .AddAgent("coded", new EveryKind().Definition)
            .BuildAsync();
        await runtime.Agents.CreateAsync("stored", Portable("Stored"));

        var stored = (await runtime.Agents.GetAsync("stored"))!;
        var listed = Assert.Single(await runtime.Agents.ListAsync(), entry => entry.Id == "stored");

        Assert.Equal(AgentDefinitionSource.Stored, stored.Source);
        Assert.Empty(stored.ProcessLocal);
        Assert.Empty(listed.ProcessLocal);
        Assert.NotEmpty((await runtime.Agents.GetAsync("coded"))!.ProcessLocal);
    }

    [Fact]
    public async Task CreateAndUpdate_RefuseProcessLocalParts_NamingTheirPaths()
    {
        await using var runtime = await Runtime(new InMemoryAgentStore())
            .AddAgent("coded", Portable("Coded"))
            .BuildAsync();
        var original = await runtime.Agents.CreateAsync("stored", Portable("Stored"));
        var local = Portable("Local")
            .WithNativeFunction(Native(AIFunctionFactory.Create(() => "native", "Native")))
            .UseChatClientMiddleware(static (client, _) => client);
        string[] paths = ["clients.Chat.middleware[0]", "functions[0]"];

        var created = await Assert.ThrowsAsync<AgentDefinitionProcessLocalException>(
            () => runtime.Agents.CreateAsync("other", local));
        var updated = await Assert.ThrowsAsync<AgentDefinitionProcessLocalException>(
            () => runtime.Agents.UpdateAsync("stored", local));

        foreach (var refusal in new[] { created, updated })
        {
            Assert.Equal(paths, refusal.Paths);
            Assert.Equal(paths, refusal.Parts.Select(static part => part.Path));
            Assert.Equal(paths.Length, refusal.Errors.Count);
            Assert.All(refusal.Errors, error => Assert.StartsWith("agent_definition_process_local: ", error));
            Assert.IsAssignableFrom<ValidationException>(refusal);
        }
        Assert.Equal("agent_definition_process_local", AgentDefinitionProcessLocalException.ErrorCode);
        Assert.Null(await runtime.Agents.GetAsync("other"));
        var unchanged = (await runtime.Agents.GetAsync("stored"))!;
        Assert.Equal("Stored", unchanged.Config.Name);
        Assert.Equal(original.UpdatedAt, unchanged.UpdatedAt);

        var errors = runtime.Agents.Validate(local);
        Assert.Equal(created.Errors, errors);
        Assert.Empty(runtime.Agents.Validate(Portable("Valid")));

        // A code agent's id stays reserved whatever the definition carries.
        await Assert.ThrowsAsync<AgentDefinitionReadOnlyException>(() => runtime.Agents.CreateAsync("coded", local));
        await Assert.ThrowsAsync<AgentDefinitionReadOnlyException>(() => runtime.Agents.UpdateAsync("coded", local));
    }

    [Fact]
    public async Task Validate_ReportsProcessLocalPartsFirst_ThenShapeErrors()
    {
        await using var runtime = await Runtime().AddAgent("coded", Portable("Coded")).BuildAsync();
        var config = Portable("Invalid").WithFunctionRetryStrategy(static (_, _, _) => Task.FromResult<TimeSpan?>(null));
        config.MaxAgenticIterations = 0;

        var errors = runtime.Agents.Validate(config);

        Assert.Equal(
            "agent_definition_process_local: 'resilience.functionRetryStrategy' is process-local and cannot be stored",
            errors[0][..errors[0].IndexOf(" (", StringComparison.Ordinal)]);
        Assert.Contains(errors.Skip(1), static error => error.Contains("MaxFunctionCallTurns", StringComparison.Ordinal));
    }

    private static string Text(IEnumerable<ProcessLocalPart> parts) =>
        string.Join("\n", parts.Select(static part =>
            $"{part.Path}|{part.Kind}|{part.Description}|{string.Join(",", part.Details.Select(static detail => $"{detail.Key}={detail.Value}"))}"));

    private static ProcessLocalPart Part(AgentDefinition definition, string path) =>
        Assert.Single(definition.ProcessLocal, part => part.Path == path);

    private static AgentRuntimeBuilder Runtime(IAgentStore? store = null)
    {
        var builder = new AgentRuntimeBuilder(TestChatProviderComposition.Create(new FakeChatClient()))
            .WithEventComposition(TestEventApplication.Composition);
        return store is null ? builder : builder.WithAgentStore(store);
    }

    private static AgentConfig Portable(string name) => new()
    {
        Name = name,
        Clients = new ClientsSettings { Chat = TestChatProviderComposition.Chat() }
    };

    private static HPDAIFunctionFactory.HPDAIFunction Native(AIFunction function) =>
        (HPDAIFunctionFactory.HPDAIFunction)HPDAIFunctionFactory.Import(function, explicitlyUngoverned: true);

    private static void Update<TConfig>(AgentConfig config, ProviderClientFamily family, Func<TConfig, TConfig> update)
        where TConfig : class, IProviderClientSettings, new() =>
        config.Clients = config.Clients.UpdateFamilyConfig(family, update);

    private static HashSet<string> AllKinds() =>
        typeof(ProcessLocalPartKinds)
            .GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(static field => field.IsLiteral)
            .Select(static field => (string)field.GetRawConstantValue()!)
            .ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// Every property marked <see cref="ProcessLocalAttribute"/> reachable from <see cref="AgentConfig"/>, other than the
    /// <see cref="ProcessLocalAttribute.OutOfBand"/> ones: those are provider payloads the configuration serializer carries with a portable
    /// definition (<c>ProviderConfig</c>, <c>ProviderOptions</c>) and the marker the framework sets on a provider reference
    /// (<c>AuthenticationIsInherited</c>), so a definition holding them is portable and the walk does not describe them.
    /// </summary>
    private static SortedSet<string> MarkedMembers()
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
            foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance))
            {
                if (property.GetCustomAttribute<ProcessLocalAttribute>() is not null)
                {
                    if (property.GetCustomAttribute<ProcessLocalAttribute>() is { OutOfBand: true })
                        continue;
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
        return marked;
    }

    /// <summary>A code definition with one or more parts of every kind; every part records any use.</summary>
    private sealed class EveryKind
    {
        private int _invocations;
        private readonly List<Probe> _probes = [];
        private readonly ProbeSourceFactory _source = new();
        private readonly CounterHarness _harness = new();

        public AgentConfig Definition { get; }

        public EveryKind()
        {
            var (chat, chatProbe) = Probe.Create<IChatClient>(new ChatClientMetadata(
                "probe-provider", new Uri("https://user:password@api.example.com:8443/v1/chat?api-key=query-secret"), "probe-model"));
            var (embeddings, embeddingsProbe) = Probe.Create<IEmbeddingGenerator<string, Embedding<float>>>(
                new EmbeddingGeneratorMetadata("probe-embeddings", null, "embedding-model"));
            var (realtime, realtimeProbe) = Probe.Create<IRealtimeClient>();
            var (images, imagesProbe) = Probe.Create<IImageGenerator>(new ImageGeneratorMetadata("probe-images", null, "image-model"));
            var (speech, speechProbe) = Probe.Create<ITextToSpeechClient>(new TextToSpeechClientMetadata("probe-tts", null, "tts-model"));
            var (transcription, transcriptionProbe) = Probe.Create<ISpeechToTextClient>(new SpeechToTextClientMetadata("probe-stt", null, "stt-model"));
            var (files, filesProbe) = Probe.Create<IHostedFileClient>(new HostedFileClientMetadata("probe-files", null));
            var (context, contextProbe) = Probe.Create<IToolMetadata>();
            var (skills, skillsProbe) = Probe.Create<ISkillSource>();
            var (strategy, strategyProbe) = Probe.Create<IImageStrategy>();
            _probes.AddRange([chatProbe, embeddingsProbe, realtimeProbe, imagesProbe, speechProbe, transcriptionProbe,
                filesProbe, contextProbe, skillsProbe, strategyProbe]);

            var config = new AgentConfig { Name = "coded", Clients = new ClientsSettings { Chat = TestChatProviderComposition.Chat() } }
                .WithProvider("test", "test-model", LiteralKey.AsSpan())
                .UseChatClientMiddleware(WrapChat)
                .WithOptionsConfiguration(_ => Interlocked.Increment(ref _invocations))
                .WithNativeFunction(Native(AIFunctionFactory.Create(Lookup, "Lookup", "Looks a value up.")))
                .AddCapabilitySource(new AgentCapabilitySourceRegistration(
                    _source, CapabilitySourceInitialLoadPolicy.Required, CapabilitySourceRefreshFailurePolicy.RetainLastKnownGood))
                .WithMcpOptions(options =>
                {
                    options.FailOnServerError = false;
                    options.HttpClientFactory = _ =>
                    {
                        Interlocked.Increment(ref _invocations);
                        throw new InvalidOperationException("invoked");
                    };
                })
                .WithToolHarness(_harness)
                .WithFunctionRetryStrategy(Retry)
                .WithModelRetryStrategy(Retry)
                .WithExternalPIIDetector((_, _) =>
                {
                    Interlocked.Increment(ref _invocations);
                    return Task.FromResult<IEnumerable<PIIMatch>>([]);
                });
            config.Clients = config.Clients with { Chat = config.Clients.Chat with { Override = ClientOverride<IChatClient>.Borrow(chat, "test", "local", "test.chat") } };
            Update<RealtimeClientSettings>(config, ProviderClientFamily.Realtime, c => c with { Override = ClientOverride<IRealtimeClient>.Borrow(realtime) });
            Update<ImageGenerationClientSettings>(config, ProviderClientFamily.ImageGeneration, c => c with { Override = ClientOverride<IImageGenerator>.Borrow(images) });
            Update<EmbeddingsClientSettings>(config, ProviderClientFamily.Embeddings, c => c with { Override = ClientOverride<IEmbeddingGenerator>.Borrow(embeddings) });
            Update<SpeechToTextClientSettings>(config, ProviderClientFamily.SpeechToText, c => c with { Override = ClientOverride<ISpeechToTextClient>.Borrow(transcription) });
            Update<HostedFilesClientSettings>(config, ProviderClientFamily.HostedFiles, c => c with { Override = ClientOverride<IHostedFileClient>.Borrow(files) });
            Update<TextToSpeechClientSettings>(config, ProviderClientFamily.TextToSpeech, c => c with
            {
                Override = ClientOverride<ITextToSpeechClient>.Borrow(speech),
                Middleware = c.Middleware.Add((client, _) =>
                {
                    Interlocked.Increment(ref _invocations);
                    return client;
                })
            });
            config.ToolHarnesses.Add(new ToolHarnessReference
            {
                // A second harness of the composition, named by its activation identity.
                Name = new AgentConfig().WithToolHarness<HPD.Agent.Tests.TestToolHarnesses.NamedWeatherToolHarness>().ToolHarnesses[0].Name,
                Context = context,
                Dependencies = new Dictionary<Type, object> { [typeof(TimeProvider)] = TimeProvider.System },
                MiddlewareOverrides = new Dictionary<Type, ToolHarnessMiddlewareFactory>
                {
                    [typeof(object)] = _ =>
                    {
                        Interlocked.Increment(ref _invocations);
                        throw new InvalidOperationException("invoked");
                    }
                },
                SkillSources = [skills],
                SkillStores = [new ToolHarnessSkillStoreSource(
                    new ContentStoreSkillStore(new InMemoryContentStore(), ContentStoreScopes.Skills),
                    new SkillQuery(IdPrefix: "support."))]
            });
            config.ImageHandling = new ImageHandlingConfig { Strategy = strategy };
            config.Streaming = config.Streaming with { Callback = _ => { Interlocked.Increment(ref _invocations); return Task.CompletedTask; } };
            Definition = config;
            // Registering a capability source reads its id once; from here on, nothing may use any part.
            _source.Uses = 0;
        }

        private IChatClient WrapChat(IChatClient client, IServiceProvider? services)
        {
            Interlocked.Increment(ref _invocations);
            return client;
        }

        private string Lookup()
        {
            Interlocked.Increment(ref _invocations);
            return "value";
        }

        private Task<TimeSpan?> Retry(Exception exception, int attempt, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _invocations);
            return Task.FromResult<TimeSpan?>(null);
        }

        public void AssertNothingInvoked()
        {
            Assert.Equal(0, _invocations);
            Assert.Equal(0, _harness.Calls);
            Assert.Equal(0, _source.Uses);
            Assert.All(_probes, static probe => Assert.Empty(probe.Calls));
        }
    }

    /// <summary>
    /// An interface implementation that answers <c>GetService</c> with the metadata it was given and records every
    /// other call.
    /// </summary>
    public class Probe : DispatchProxy
    {
        private readonly Dictionary<Type, object> _services = [];

        public List<string> Calls { get; } = [];

        public static (T Client, Probe Probe) Create<T>(params object[] services)
            where T : class
        {
            var client = DispatchProxy.Create<T, Probe>();
            var probe = (Probe)(object)client;
            foreach (var service in services)
                probe._services[service.GetType()] = service;
            return (client, probe);
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod is { Name: "GetService" } && args is [Type serviceType, _])
                return _services.GetValueOrDefault(serviceType);
            lock (Calls)
                Calls.Add(targetMethod?.Name ?? "unknown");
            return targetMethod?.Name == nameof(IDisposable.Dispose)
                ? null
                : throw new InvalidOperationException($"{targetMethod?.Name} was invoked.");
        }
    }

    private sealed class ProbeSourceFactory : IAgentCapabilitySourceFactory
    {
        public int Uses;

        public CapabilitySourceId Id
        {
            get
            {
                Interlocked.Increment(ref Uses);
                return CapabilitySourceId.Create("test.probe");
            }
        }

        public ValueTask<IAgentCapabilitySource> CreateAsync(IServiceProvider? services, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Uses);
            throw new InvalidOperationException("invoked");
        }
    }
}
